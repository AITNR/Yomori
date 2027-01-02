"""P11 offline source checks for existing page safeguards, not WinUI runtime tests."""
import re
import unittest
from xml.etree import ElementTree as ET

if __package__:
    from . import verify_tasks_script_settings as cs
else:
    import verify_tasks_script_settings as cs


def code(source):
    return cs.collapse_ws(cs.mask_csharp(source))


def method(page, name):
    return code(cs.method_body(cs.read_text(cs.VIEWS / f"{page}.cs"), name))


def source_method(path, name):
    return cs.collapse_ws(cs.mask_csharp(cs.method_body(cs.read_text(path), name), keep_strings=True))


def block(body, header):
    """Restrict checks to the named branch or callback, including nested blocks."""
    marker = header + " {"
    start = body.find(marker)
    cs.require(start >= 0, f"Missing block: {header}")
    opening = start + len(marker) - 1
    end = cs.matching_delimiter(body, opening, "{", "}")
    cs.require(end >= 0, f"Unbalanced block: {header}")
    return body[opening + 1:end].strip()


def check_subscriptions(enter, leave, pairs):
    for event, handler in pairs:
        remove = f"{event} -= {handler};"
        add = f"{event} += {handler};"
        cs.require_in_order(enter, remove, add, where=f"enter: {event}")
        cs.require(enter.count(add) == 1, f"duplicate subscription: {event}")
        cs.require(remove in leave, f"missing unsubscribe: {event}")


def account_policy_command_issues(body):
    issues = []

    def require_token(token):
        if token not in body:
            issues.append(f"missing `{token}`")

    for token in (
            "var previous = CaptureSettingsUiSnapshot().ChannelPasswordNeverExpires;",
            "accounts = GetChannelPolicyAccounts();",
            "applied = await ApplyChannelPasswordPolicyAsync(accounts, neverExpires, correlation).ConfigureAwait(false);",
            "if (!applied.AllOk)",
            "TryRollbackChannelPasswordPolicyAsync(accounts, currentPolicy, correlation).ConfigureAwait(false)",
            "var aligned = accounts.Count == 0 || partialRollback;",
            "return new(false, false, partialRollback, aligned, currentPolicy, applied.Summary, applied.Changed,",
            "await RunOnUiThreadAsync(() =>",
            "saved = TrySaveChannelPasswordNeverExpires(neverExpires, correlation);",
            "actual = RdpSettings.ChannelPasswordNeverExpires;",
            "if (saved)",
            "return new(true, true, false, true, actual, applied.Summary, applied.Changed",
            "var needsRollback = actual != neverExpires && accounts.Count > 0;",
            "TryRollbackChannelPasswordPolicyAsync(accounts, actual, correlation).ConfigureAwait(false)",
            "var rolledBack = needsRollback && rollbackOk;",
            "var systemAligned = !needsRollback || rollbackOk;",
            "return new(true, false, rolledBack, systemAligned, actual, applied.Summary, applied.Changed,"):
        require_token(token)

    if not issues:
        try:
            cs.require_in_order(
                body,
                "accounts = GetChannelPolicyAccounts();",
                "applied = await ApplyChannelPasswordPolicyAsync(accounts, neverExpires, correlation).ConfigureAwait(false);",
                "if (!applied.AllOk)",
                "TryRollbackChannelPasswordPolicyAsync(accounts, currentPolicy, correlation).ConfigureAwait(false)",
                "var aligned = accounts.Count == 0 || partialRollback;",
                "return new(false, false, partialRollback, aligned, currentPolicy, applied.Summary, applied.Changed,",
                "await RunOnUiThreadAsync(() =>",
                "saved = TrySaveChannelPasswordNeverExpires(neverExpires, correlation);",
                "actual = RdpSettings.ChannelPasswordNeverExpires;",
                "if (saved)",
                "return new(true, true, false, true, actual, applied.Summary, applied.Changed",
                "var needsRollback = actual != neverExpires && accounts.Count > 0;",
                "TryRollbackChannelPasswordPolicyAsync(accounts, actual, correlation).ConfigureAwait(false)",
                "var rolledBack = needsRollback && rollbackOk;",
                "var systemAligned = !needsRollback || rollbackOk;",
                "return new(true, false, rolledBack, systemAligned, actual, applied.Summary, applied.Changed,",
                where="account policy VM command")
            execution_failure = block(body, "if (!applied.AllOk)")
            cs.require("TrySaveChannelPasswordNeverExpires" not in execution_failure,
                       "execution failure must not save the target config")
            cs.require("return new(false, false, partialRollback, aligned, currentPolicy" in execution_failure,
                       "execution failure must return actual previous config")
            saved_success = block(body, "if (saved)")
            cs.require("return new(true, true, false, true, actual, applied.Summary, applied.Changed" in saved_success,
                       "saved result must use actual config state")
            if body.count("AppendLog(") < 4:
                issues.append("command does not log each outcome")
            if body.count("FailureLog.Write(") < 3:
                issues.append("command does not record failure diagnostics")
        except AssertionError as error:
            issues.append(str(error))
    return issues


def account_policy_page_issues(handler):
    issues = []
    entry = "var generation = _loadGeneration; if (!IsCurrentLoad(generation)) return;"
    if entry not in handler:
        issues.append("page does not capture and check its load generation")
    if "result = await VM.ApplySpecialSettingAsync(command).ConfigureAwait(false);" not in handler:
        issues.append("page does not await the VM account policy command")
    for forbidden in ("VM.GetChannelPolicyAccounts", "VM.ApplyChannelPasswordPolicyAsync",
                      "VM.TrySaveChannelPasswordNeverExpires", "VM.AppendLog"):
        if forbidden in handler:
            issues.append(f"page still owns account policy work: {forbidden}")
    callbacks = handler.split("RunOnUi(DispatcherQueue, () =>")
    if len(callbacks) < 3:
        issues.append("page must render both failure and normal command results")
    for callback in callbacks[1:]:
        callback = callback.split("}, correlation);", 1)[0].lstrip()
        if not callback.startswith("{ if (!IsCurrentLoad(generation)) return;"):
            issues.append("UI callback renders or writes controls before checking the load generation")
    return issues


TASK_PAGE_GUARD = "if (!IsCurrentPage(generation)) return;"


def without_immediate_guard(body, action):
    index = body.index(action)
    prefix = body[:index].rstrip()
    cs.require(prefix.endswith(TASK_PAGE_GUARD),
               f"expected immediate generation guard before {action!r}")
    start = len(prefix) - len(TASK_PAGE_GUARD)
    return (body[:start] + body[start + len(TASK_PAGE_GUARD):]).strip()


def choose_directory_guard_issues(body):
    issues = []

    def require_immediate(action, label):
        index = body.find(action)
        if index < 0:
            issues.append(f"missing {label}")
        elif not body[:index].rstrip().endswith(TASK_PAGE_GUARD):
            issues.append(f"{label} lacks an immediate generation guard")

    def require_after_await(call, label):
        cursor = 0
        found = False
        while True:
            index = body.find(call, cursor)
            if index < 0:
                break
            found = True
            semicolon = body.find(";", index + len(call))
            if semicolon < 0 or not body[semicolon + 1:].lstrip().startswith(TASK_PAGE_GUARD):
                issues.append(f"{label} lacks a generation guard after await")
                break
            cursor = semicolon + 1
        if not found:
            issues.append(f"missing {label}")

    entry = f"var generation = _loadGeneration; {TASK_PAGE_GUARD}"
    if entry not in body:
        issues.append("method entry does not capture and check generation")
    if "_isPageLoaded" in body:
        issues.append("method still relies on _isPageLoaded")
    if "CanSetScriptPath(task, channelId)" in body:
        issues.append("method still uses the non-generation path check")
    if body.count("CanSetScriptPath(task, channelId, generation)") < 3:
        issues.append("script path writes do not consistently use the generation check")

    for pattern, label in (
            ("if (_scriptFolderTask is not null && _scriptFolderGeneration == generation",
             "selector busy state is not generation scoped"),
            ("var result = await DialogHelper.ShowAsync(dialog); " + TASK_PAGE_GUARD,
             "remote dialog continuation lacks a guard"),
            ("var directory = await DialogHelper.PickFolderAsync(); " + TASK_PAGE_GUARD,
             "folder picker continuation lacks a guard"),
            ("var entries = await Task.Run(() => ScriptPackageService.FindEntries(project, directory, "
             "includeSubdirectories: true, includeOneDragonSource: includeSource, library: library)); "
             + TASK_PAGE_GUARD, "entry scan continuation lacks a guard"),
            ("path = await PickUnlistedScriptEntryAsync(project, directory, () => IsCurrentPage(generation)); "
             + TASK_PAGE_GUARD, "unlisted picker continuation lacks a guard"),
            ("path = await ChooseScriptEntryAsync(project, entries, directory, () => IsCurrentPage(generation)); "
             + TASK_PAGE_GUARD, "entry chooser continuation lacks a guard"),
            ("var onUi = await DialogHelper.ToUiThreadAsync(window); "
             "var stillCurrent = IsCurrentPage(generation);", "finally continuation lacks a guard"),
            ("if (onUi && _scriptFolderGeneration == generation && ReferenceEquals(_scriptFolderTask, task)) { "
             "_scriptFolderTask = null; _scriptFolderGeneration = 0; if (stillCurrent) RefreshScriptSummary(EditorTask); }",
             "selector cleanup is not guarded by generation and task identity")):
        if pattern not in body:
            issues.append(label)

    for call, label in (
            ("var result = await DialogHelper.ShowAsync(dialog)", "remote dialog await"),
            ("var directory = await DialogHelper.PickFolderAsync()", "folder picker await"),
            ("var entries = await Task.Run(", "entry scan await"),
            ("path = await PickUnlistedScriptEntryAsync(", "unlisted picker await"),
            ("path = await ChooseScriptEntryAsync(", "entry chooser await"),
            ("if (!await DialogHelper.ToUiThreadAsync(window)) return", "UI-thread marshal await"),
            ('await DialogHelper.ShowMessageAsync("路径格式不正确"', "remote path error await"),
            ('await DialogHelper.ShowMessageAsync("请选择 EXE 启动器"', "OneDragon warning await"),
            ('await DialogHelper.ShowMessageAsync("无法绑定脚本目录"', "bind error await")):
        require_after_await(call, label)

    require_immediate('if (path is not null && CanSetScriptPath(task, channelId, generation)',
                      "shared TaskConfig write entry")
    require_immediate('await DialogHelper.ShowMessageAsync("路径格式不正确"', "remote path error dialog")
    require_immediate('await DialogHelper.ShowMessageAsync("请选择 EXE 启动器"', "OneDragon source warning")
    require_immediate("SetCatalogScriptPath(task, library, project, path, useEntryDefaults);",
                      "shared TaskConfig write")
    require_immediate("await DialogHelper.ShowMessageAsync(\"无法绑定脚本目录\"", "bind error dialog")
    return issues


GENERAL_BOOLEAN_SETTINGS = (
    ("ShutdownAfterDone", "ShutdownAfterDoneSwitch"),
    ("AutoExitAfterDone", "AutoExitAfterDoneSwitch"),
    ("EnableTimeoutScreenshot", "EnableTimeoutScreenshotSwitch"),
    ("EnableLogErrorScreenshot", "EnableLogErrorScreenshotSwitch"),
    ("TrimWorkingSetOnIdle", "TrimWorkingSetOnIdleSwitch"),
    ("NotifyOnTaskDone", "NotifyOnTaskDoneSwitch"),
    ("NotifyOnChannelDone", "NotifyOnChannelDoneSwitch"),
    ("NotifyOnAllDone", "NotifyOnAllDoneSwitch"),
    ("NotifyLocalTaskDone", "NotifyLocalTaskDoneSwitch"),
    ("AudioEnabled", "RdpAudioEnabledSwitch"),
    ("GfxEnabled", "RdpGfxEnabledSwitch"),
)

GENERAL_BOOLEAN_OPERATIONS = {
    "ShutdownAfterDone": "settings.shutdown-after-done",
    "AutoExitAfterDone": "settings.auto-exit-after-done",
    "EnableTimeoutScreenshot": "settings.timeout-screenshot",
    "EnableLogErrorScreenshot": "settings.log-error-screenshot",
    "TrimWorkingSetOnIdle": "settings.trim-working-set-on-idle",
    "NotifyOnTaskDone": "settings.notify-task",
    "NotifyOnChannelDone": "settings.notify-channel",
    "NotifyOnAllDone": "settings.notify-all",
    "NotifyLocalTaskDone": "settings.notify-local-task",
    "AudioEnabled": "settings.rdp-audio",
    "GfxEnabled": "settings.rdp-gfx",
}


def boolean_owner(prop):
    return "RdpConfig" if prop.startswith("Notify") or prop in ("AudioEnabled", "GfxEnabled") else "AppConfig"


def boolean_config(prop):
    return f"Config.Rdp.{prop}" if boolean_owner(prop) == "RdpConfig" else f"Config.{prop}"


def source_method_text(source, name):
    masked = cs.mask_csharp(source)
    preserved = cs.mask_csharp(source, keep_strings=True)
    pattern = (
        r"\b(?:private|internal|public|protected)\s+"
        r"(?:(?:static|async|sealed|override|virtual|new|extern|unsafe)\s+)*"
        r"[\w.<>?\[\]]+\s+" + re.escape(name) + r"\s*\("
    )
    declarations = list(re.finditer(pattern, masked))
    cs.require(
        len(declarations) == 1,
        f"{name}: expected exactly one method declaration, found {len(declarations)}")
    opening = masked.find("(", declarations[0].end() - 1)
    close_paren = cs.matching_delimiter(masked, opening, "(", ")")
    cs.require(close_paren >= 0, f"{name}: unbalanced parameter list")
    cursor = close_paren + 1
    while cursor < len(masked) and masked[cursor].isspace():
        cursor += 1
    if cursor < len(masked) and masked[cursor] == "{":
        end = cs.matching_delimiter(masked, cursor, "{", "}")
        cs.require(end >= 0, f"{name}: unbalanced method body")
        return cs.collapse_ws(preserved[cursor:end + 1])
    cs.require(masked.startswith("=>", cursor), f"{name}: unsupported method form")
    depth = 0
    for index in range(cursor + 2, len(masked)):
        char = masked[index]
        if char in "([{":
            depth += 1
        elif char in ")]}":
            depth -= 1
        elif char == ";" and depth == 0:
            return cs.collapse_ws(preserved[cursor:index + 1])
    raise AssertionError(f"{name}: unterminated expression body")


def mutate_method(source, name, old, new):
    flattened = cs.collapse_ws(cs.mask_csharp(source, keep_strings=True))
    method_text = source_method_text(flattened, name)
    cs.require(old in method_text, f"{name}: mutation target not found: {old}")
    mutated_method = method_text.replace(old, new, 1)
    return flattened.replace(method_text, mutated_method, 1)


def split_top_level(text, separator):
    items = []
    start = 0
    depth = 0
    quote = None
    escaped = False
    for index, char in enumerate(text):
        if quote is not None:
            if escaped:
                escaped = False
            elif char == "\\" and quote == '"':
                escaped = True
            elif char == quote:
                quote = None
            continue
        if char in "\"'":
            quote = char
        elif char in "([{":
            depth += 1
        elif char in ")]}":
            depth -= 1
        elif char == separator and depth == 0:
            item = text[start:index].strip()
            if item:
                items.append(item)
            start = index + 1
    tail = text[start:].strip()
    if tail:
        items.append(tail)
    return items


def switch_expression_arms(text, where):
    masked = cs.mask_csharp(text)
    match = re.search(r"\bswitch\s*\{", masked)
    cs.require(match is not None, f"{where}: missing switch expression")
    opening = masked.find("{", match.start())
    closing = cs.matching_delimiter(masked, opening, "{", "}")
    cs.require(closing >= 0, f"{where}: unbalanced switch expression")
    arms = []
    for arm in split_top_level(text[opening + 1:closing], ","):
        cs.require("=>" in arm, f"{where}: switch arm missing `=>`")
        label, rhs = arm.split("=>", 1)
        label = label.strip()
        if len(label) >= 2 and label[0] == '"' and label[-1] == '"':
            label = label[1:-1]
        arms.append((label, rhs.strip()))
    return arms


def exact_mapping_issues(actual, expected, where):
    issues = []
    expected_map = dict(expected)
    seen = {}
    for key, value in actual:
        if key in seen:
            if seen[key] == value:
                issues.append(f"{where}: duplicate mapping for {key}")
            else:
                issues.append(
                    f"{where}: conflicting mappings for {key}: {seen[key]} and {value}")
            continue
        seen[key] = value
    for key, value in expected:
        if key not in seen:
            issues.append(f"{where}: missing mapping for {key}")
        elif seen[key] != value:
            issues.append(f"{where}: {key} maps to {seen[key]}, expected {value}")
    for key in seen:
        if key not in expected_map:
            issues.append(f"{where}: unexpected mapping for {key}")
    return issues


def switch_mapping_issues(method_text, expected, where, *, key_prefix="", default_rhs=None):
    issues = []
    try:
        arms = switch_expression_arms(method_text, where)
        defaults = [rhs for label, rhs in arms if label == "_"]
        pairs = []
        for label, rhs in arms:
            if label == "_":
                continue
            if key_prefix and label.startswith(key_prefix):
                label = label[len(key_prefix):]
            pairs.append((label, rhs))
        issues.extend(exact_mapping_issues(pairs, expected, where))
        if default_rhs is None:
            if defaults:
                issues.append(f"{where}: unexpected default arm")
        elif len(defaults) != 1:
            issues.append(f"{where}: expected exactly one default arm, found {len(defaults)}")
        elif defaults[0] != default_rhs:
            issues.append(f"{where}: default maps to {defaults[0]}, expected {default_rhs}")
    except (AssertionError, ValueError) as error:
        issues.append(str(error))
    return issues


def record_fields(signature, where):
    opening = signature.find("(")
    closing = cs.matching_delimiter(signature, opening, "(", ")")
    cs.require(opening >= 0 and closing >= 0, f"{where}: unbalanced record signature")
    fields = []
    for item in split_top_level(signature[opening + 1:closing], ","):
        cs.require(" " in item, f"{where}: invalid field `{item}`")
        field_type, field_name = item.rsplit(" ", 1)
        fields.append((field_name, field_type.strip()))
    return fields


def constructor_mapping(body, parameters, where):
    masked = cs.mask_csharp(body)
    matches = list(re.finditer(r"\breturn\s+new(?:\s+SettingsReadOnlySnapshot)?\s*\(", masked))
    cs.require(len(matches) == 1, f"{where}: expected exactly one snapshot constructor")
    opening = masked.find("(", matches[0].start())
    closing = cs.matching_delimiter(masked, opening, "(", ")")
    cs.require(closing >= 0, f"{where}: unbalanced snapshot constructor")
    arguments = split_top_level(body[opening + 1:closing], ",")
    cs.require(
        len(arguments) == len(parameters),
        f"{where}: snapshot constructor has {len(arguments)} arguments for {len(parameters)} fields")
    return list(zip((name for name, _ in parameters), arguments))


def general_boolean_binding_issues(vm_source):
    issues = []
    properties = [prop for prop, _ in GENERAL_BOOLEAN_SETTINGS]
    try:
        vm = code(vm_source)
        enum_match = re.search(r"\benum\s+SettingKey\s*\{(?P<body>[^}]*)\}", vm)
        cs.require(enum_match is not None, "missing SettingKey enum")
        enum_members = []
        for item in split_top_level(enum_match.group("body"), ","):
            member = re.match(r"[A-Za-z_]\w*", item)
            if member is None:
                issues.append(f"SettingKey enum: invalid member `{item}`")
            else:
                enum_members.append((member.group(0), member.group(0)))
        issues.extend(exact_mapping_issues(
            enum_members, [(prop, prop) for prop in properties], "SettingKey enum"))

        signature = record_signature(vm, "SettingsReadOnlySnapshot")
        fields = record_fields(signature, "SettingsReadOnlySnapshot")
        expected_fields = (
            [(prop, "bool") for prop in properties]
            + [(f"{prop}Revision", "long") for prop in properties]
            + [(f"{prop}RequestId", "string") for prop in properties]
            + [("Revision", "long"), ("RequestId", "string")]
        )
        issues.extend(exact_mapping_issues(fields, expected_fields, "SettingsReadOnlySnapshot fields"))

        capture = source_method_text(vm_source, "CaptureSettingsReadOnlySnapshot")
        try:
            cs.require_in_order(
                capture,
                "EnsureSettingsBooleanWatch();",
                "lock (_settingsBooleanGate)",
                "return new(",
                where="CaptureSettingsReadOnlySnapshot")
        except AssertionError as error:
            issues.append(str(error))
        constructor = constructor_mapping(capture, fields, "CaptureSettingsReadOnlySnapshot")
        expected_snapshot = (
            [(prop, boolean_config(prop)) for prop in properties]
            + [(f"{prop}Revision", f"_settingsBooleanRevisions[(int)SettingKey.{prop}]")
               for prop in properties]
            + [(f"{prop}RequestId", f"_settingsBooleanRequestIds[(int)SettingKey.{prop}]")
               for prop in properties]
            + [("Revision", "_settingsBooleanRequestRevision"),
               ("RequestId", "_settingsBooleanRequestId")]
        )
        issues.extend(exact_mapping_issues(
            constructor, expected_snapshot, "CaptureSettingsReadOnlySnapshot fields"))

        ensure = source_method_text(vm_source, "EnsureSettingsBooleanWatch")
        cs.require_in_order(
            ensure,
            "lock (_settingsBooleanGate)",
            "if (_settingsBooleanWatchAttached != 0) return;",
            "_settingsBooleanWatchAttached = 1;",
            "Config.PropertyChanged += OnSettingsBooleanPropertyChanged;",
            "Config.Rdp.PropertyChanged += OnSettingsBooleanPropertyChanged;",
            where="EnsureSettingsBooleanWatch")
        if ensure.count("Config.PropertyChanged +=") != 1 or ensure.count("Config.Rdp.PropertyChanged +=") != 1:
            issues.append("EnsureSettingsBooleanWatch must attach exactly one property watch")

        try_get = source_method_text(vm_source, "TryGetSettingKey")
        property_cases = re.findall(
            r"case nameof\((AppConfig|RdpConfig)\.(\w+)\)\s*:\s*key\s*=\s*SettingKey\.(\w+)\s*;\s*return\s+true\s*;",
            try_get)
        issues.extend(exact_mapping_issues(
            [(f"{owner}.{prop}", key) for owner, prop, key in property_cases],
            [(f"{boolean_owner(prop)}.{prop}", prop) for prop in properties], "TryGetSettingKey"))
        case_count = len(re.findall(r"\bcase\b", try_get))
        if case_count != len(properties) or case_count != len(property_cases):
            issues.append(
                f"TryGetSettingKey: expected {len(properties)} property cases, "
                f"found {case_count} cases and {len(property_cases)} complete mappings")

        issues.extend(switch_mapping_issues(
            source_method_text(vm_source, "ReadSettingsBoolean"),
            [(prop, boolean_config(prop)) for prop in properties],
            "ReadSettingsBoolean",
            key_prefix="SettingKey.",
            default_rhs="false"))

        write = source_method_text(vm_source, "WriteSettingsBoolean")
        write_cases = re.findall(
            r"case SettingKey\.(\w+)\s*:\s*(Config(?:\.Rdp)?\.\w+)\s*=\s*value\s*;\s*return\s*;",
            write)
        issues.extend(exact_mapping_issues(
            write_cases, [(prop, boolean_config(prop)) for prop in properties], "WriteSettingsBoolean"))
        case_count = len(re.findall(r"\bcase\b", write))
        if case_count != len(properties) or case_count != len(write_cases):
            issues.append(
                f"WriteSettingsBoolean: expected {len(properties)} key cases, "
                f"found {case_count} cases and {len(write_cases)} complete mappings")

        issues.extend(switch_mapping_issues(
            source_method_text(vm_source, "SettingsBooleanOperation"),
            [(prop, f'"{GENERAL_BOOLEAN_OPERATIONS[prop]}"') for prop in properties],
            "SettingsBooleanOperation",
            key_prefix="SettingKey.",
            default_rhs='throw new ArgumentOutOfRangeException(nameof(key))'))
    except (AssertionError, ValueError) as error:
        issues.append(str(error))
    return issues


def general_boolean_page_mapping_issues(page_source):
    properties = [prop for prop, _ in GENERAL_BOOLEAN_SETTINGS]
    issues = []
    issues.extend(switch_mapping_issues(
        source_method_text(page_source, "GeneralBooleanSettingKeyFor"),
        [(switch, f"SettingKey.{prop}") for prop, switch in GENERAL_BOOLEAN_SETTINGS],
        "GeneralBooleanSettingKeyFor",
        default_rhs="null"))
    issues.extend(switch_mapping_issues(
        source_method_text(page_source, "ReadGeneralBooleanSetting"),
        [(prop, f"snapshot.{prop}") for prop in properties],
        "ReadGeneralBooleanSetting",
        key_prefix="SettingKey.",
        default_rhs="false"))
    issues.extend(switch_mapping_issues(
        source_method_text(page_source, "ReadGeneralBooleanSettingRevision"),
        [(prop, f"snapshot.{prop}Revision") for prop in properties],
        "ReadGeneralBooleanSettingRevision",
        key_prefix="SettingKey.",
        default_rhs="0"))
    issues.extend(switch_mapping_issues(
        source_method_text(page_source, "GeneralBooleanSettingToggle"),
        [(prop, switch) for prop, switch in GENERAL_BOOLEAN_SETTINGS],
        "GeneralBooleanSettingToggle",
        key_prefix="SettingKey.",
        default_rhs="null"))
    return issues


def method_from_source(source, name):
    return code(cs.method_body(source, name))


def record_signature(body, name):
    start = body.find(f"record {name}(")
    if start < 0:
        start = body.find(f"record struct {name}(")
    cs.require(start >= 0, f"missing record: {name}")
    opening = body.find("(", start)
    closing = cs.matching_delimiter(body, opening, "(", ")")
    cs.require(closing >= 0, f"unbalanced record: {name}")
    return body[start:closing + 1]


def general_boolean_xaml_issues(xaml_source):
    issues = []
    try:
        root = ET.fromstring(xaml_source)
    except ET.ParseError as error:
        return [f"invalid XAML: {error}"]
    handler_switches = root.findall(
        f".//{{*}}ToggleSwitch[@Toggled='OnGeneralBooleanSettingToggled']")
    actual_mappings = []
    for switch in handler_switches:
        name = switch.get(cs.XAML_NAME) or ""
        tag = switch.get("Tag") or ""
        actual_mappings.append((name, tag))
        if switch.get("IsOn") is not None:
            issues.append(f"{name or '<unnamed>'} bypasses the revisioned display projection")
    issues.extend(exact_mapping_issues(
        actual_mappings,
        [(name, prop) for prop, name in GENERAL_BOOLEAN_SETTINGS],
        "general boolean XAML switches"))
    for prop, name in GENERAL_BOOLEAN_SETTINGS:
        matches = root.findall(f".//{{*}}ToggleSwitch[@{cs.XAML_NAME}='{name}']")
        if len(matches) != 1:
            issues.append(f"expected exactly one switch named {name}, found {len(matches)}")
            continue
        switch = matches[0]
        if switch.get("Tag") != prop or switch.get("IsOn") is not None:
            issues.append(f"{name} must take its value only through the displayed revision for {prop}")
        if switch.get("Toggled") != "OnGeneralBooleanSettingToggled":
            issues.append(f"{name} must use OnGeneralBooleanSettingToggled")
        bindings = [element.get("IsOn") or "" for element in root.iter()
                    if f".{prop}" in (element.get("IsOn") or "") or prop in (element.get("IsOn") or "")]
        if any("Mode=TwoWay" in binding for binding in bindings):
            issues.append(f"{prop} still has a TwoWay binding")
    return issues


def general_boolean_page_issues(xaml_source, page_source):
    issues = list(general_boolean_xaml_issues(xaml_source))
    issues.extend(general_boolean_page_mapping_issues(page_source))
    page = code(page_source)
    for prop, _ in GENERAL_BOOLEAN_SETTINGS:
        for forbidden in (f"{boolean_config(prop)} =", f"VM.RdpSettings.{prop} ="):
            if forbidden in page:
                issues.append(f"page still writes mutable config: {forbidden}")

    handler = method_from_source(page_source, "OnGeneralBooleanSettingToggled")
    for token in (
            "_syncingGeneralBooleanSettings",
            "_unloaded",
            "!IsLoaded",
            "var generation = _loadGeneration;",
            "if (_generalBooleanDisplayed[index] is not { } snapshot) return;",
            "GeneralBooleanSettingKeyFor(toggle) is not { } key",
            "var current = ReadGeneralBooleanSetting(snapshot, key);",
            "var requested = toggle.IsOn;",
            "if (current == requested) return;",
            "var index = (int)key;",
            "if (_generalBooleanPendingCommands[index] > 0)",
            "ApplyGeneralBooleanSettingToggle(toggle, _generalBooleanPendingValues[index]);",
            "_generalBooleanPendingValues[index] = requested;",
            "_generalBooleanPendingCommands[index]++;",
            "var command = new SetSettingsBooleanCommand(",
            "ReadGeneralBooleanSettingRevision(snapshot, key)",
            "Guid.NewGuid().ToString(",
            "[..12]",
            "if (!queue.TryEnqueue(() => SubmitGeneralBooleanSetting(command, generation, toggle)))",
            "ReleaseGeneralBooleanCommand(key);",
            "FailureLog.Write(",
            "if (IsCurrentLoad(generation))",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);"):
        if token not in handler:
            issues.append(f"toggle handler missing `{token}`")
    if re.search(r"\bSetSettingsBoolean(?:Async)?\s*\(", handler):
        issues.append("toggle handler must not submit the VM command directly")
    if handler.count("SubmitGeneralBooleanSetting(") != 2 or (
            "if (key == SettingKey.TrimWorkingSetOnIdle) { SubmitGeneralBooleanSetting(command, generation, toggle); return; }"
            not in handler):
        issues.append("only Trim may submit immediately; other switches must use the queued callback")

    submit = method_from_source(page_source, "SubmitGeneralBooleanSetting")
    applied = "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);"
    try:
        if not submit.startswith("{ if (!IsCurrentLoad(generation)) return;"):
            issues.append("stale request must be rejected before the VM write")
        cs.require_in_order(
            submit,
            "var result = await Preferences.SetSettingsBooleanAsync(command);",
            "if (!IsCurrentLoad(generation)) return;",
            "if (!result.Saved)",
            "finally",
            where="general boolean result rendering")
        finish = block(submit, "finally")
        guarded = block(finish, "if (IsCurrentLoad(generation))")
        if guarded != f"ReleaseGeneralBooleanCommand(command.Key); {applied}":
            issues.append("settled toggle must release pending state and re-read actual values for the current generation")
    except (AssertionError, ValueError) as error:
        issues.append(str(error))

    apply_settings = method_from_source(page_source, "ApplyGeneralBooleanSettings")
    if "bool skipPendingCommands = false" not in page_source:
        issues.append("snapshot refresh must default to applying all settings")
    try:
        cs.require_in_order(
            apply_settings,
            "if (skipPendingCommands && _generalBooleanPendingCommands[(int)key] > 0)",
            "continue;",
            "_generalBooleanDisplayed[(int)key] = snapshot;",
            "ApplyGeneralBooleanSettingToggle(toggle, ReadGeneralBooleanSetting(snapshot, key));",
            where="general boolean snapshot refresh")
    except AssertionError as error:
        issues.append(str(error))

    release = method_from_source(page_source, "ReleaseGeneralBooleanCommand")
    try:
        cs.require_in_order(
            release,
            "var index = (int)key;",
            "if (_generalBooleanPendingCommands[index] > 0)",
            "_generalBooleanPendingCommands[index]--;",
            where="general boolean pending release")
    except AssertionError as error:
        issues.append(str(error))

    apply = method_from_source(page_source, "ApplyGeneralBooleanSettingToggle")
    try:
        cs.require_in_order(
            apply,
            "var wasSyncing = _syncingGeneralBooleanSettings;",
            "_syncingGeneralBooleanSettings = true;",
            "try { toggle.IsOn = value; }",
            "finally { _syncingGeneralBooleanSettings = wasSyncing; }",
            where="programmatic toggle suppression")
    except AssertionError as error:
        issues.append(str(error))

    sync = method_from_source(page_source, "SyncSettingsSnapshot")
    if applied not in sync:
        issues.append("reload must apply the read-only snapshot without overwriting pending commands")

    external = method_from_source(page_source, "OnReadinessPropertyChanged")
    try:
        cs.require_in_order(
            external,
            "var generation = _loadGeneration;",
            "case nameof(BooleanSettingsModel.SettingsSnapshot):",
            "RunOnUi(DispatcherQueue, () =>",
            "if (IsCurrentLoad(generation))",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);",
            where="external general boolean refresh")
    except AssertionError as error:
        issues.append(str(error))

    ctor = method_from_source(page_source, "SettingsPage")
    try:
        enter = block(ctor, "Loaded += async (_, _) =>")
        cs.require_in_order(enter, "var generation = ++_loadGeneration;", "Array.Clear(_generalBooleanPendingCommands);",
                            "Array.Clear(_generalBooleanDisplayed);", "SyncSettingsSnapshot();", where="settings reload")
        leave = block(ctor, "Unloaded += (_, __) =>")
        cs.require_in_order(leave, "_unloaded = true;", "_loadGeneration++;", "Array.Clear(_generalBooleanPendingCommands);", "Array.Clear(_generalBooleanDisplayed);", where="settings unload")
    except (AssertionError, ValueError) as error:
        issues.append(str(error))
    return issues


def general_boolean_command_issues(vm_source):
    issues = general_boolean_binding_issues(vm_source)
    vm = code(vm_source)
    try:
        snapshot = record_signature(vm, "SettingsReadOnlySnapshot")
        for prop, _ in GENERAL_BOOLEAN_SETTINGS:
            for token in (f"bool {prop}", f"long {prop}Revision", f"string {prop}RequestId"):
                if token not in snapshot:
                    issues.append(f"snapshot missing `{token}`")
        for token in ("long Revision", "string RequestId"):
            if token not in snapshot:
                issues.append(f"snapshot missing `{token}`")
        for field_name, type_pattern in (
                ("_settingsBooleanRequestId", r"string\s+"),
                ("_settingsBooleanRequestIds", r"string\s*\[\]\s+")):
            initializer = re.search(
                rf"\b{type_pattern}{field_name}\s*=\s*(?P<value>[^;]+);",
                vm_source,
            )
            if initializer is None:
                issues.append(f"missing non-null initializer for {field_name}")
                continue
            value = code(initializer.group("value"))
            if re.search(r"\bnew\s+string\s*\[\s*\d+\s*\]", value):
                issues.append(f"{field_name} must not use a null-filled string array")
            if re.search(r"\b(?:null|default)\b", value):
                issues.append(f"{field_name} must not be initialized with null")
        for forbidden in ("AppConfig", "RdpSettings", "Action", "Func<", "Delegate",
                          "object ", "Dictionary<", "List<"):
            if forbidden in snapshot:
                issues.append(f"snapshot carries mutable or external reference: {forbidden}")

        command = record_signature(vm, "SetSettingsBooleanCommand")
        for token in ("SettingKey Key", "bool Value", "long ExpectedRevision", "string RequestId"):
            if token not in command:
                issues.append(f"command missing `{token}`")
        for forbidden in ("AppConfig", "RdpSettings", "Action", "Func<", "Delegate", "object "):
            if forbidden in command:
                issues.append(f"command carries mutable or external reference: {forbidden}")

        result = record_signature(vm, "SetSettingsBooleanResult")
        for token in ("bool ActualValue", "long Revision", "bool Saved", "bool RolledBack",
                      "string Error", "string RequestId"):
            if token not in result:
                issues.append(f"result missing `{token}`")
        for name, signature in (
                ("SettingsReadOnlySnapshot", snapshot),
                ("SetSettingsBooleanCommand", command),
                ("SetSettingsBooleanResult", result)):
            if re.search(r"\b\w*RequestId\s*=\s*(?:null|default)\b", signature):
                issues.append(f"{name} must not default RequestId to null")

        body = method_from_source(vm_source, "SetSettingsBoolean")
        cs.require_in_order(
            body,
            "EnsureSettingsBooleanWatch();",
            "if (command.ExpectedRevision != currentRevision)",
            "previous = ReadSettingsBoolean(command.Key);",
            "saved = TrySaveEdit(",
            "() => WriteSettingsBoolean(command.Key, command.Value)",
            "() => WriteSettingsBoolean(command.Key, previous)",
            "catch (Exception exception)",
            "if (!saved)",
            "return new(actual, revision, saved, rolledBack, error, requestId);",
            where="settings boolean command")
        stale = block(body, "if (command.ExpectedRevision != currentRevision)")
        if "return new(ReadSettingsBoolean(command.Key), currentRevision, false, false," not in stale:
            issues.append("stale revision must return the current actual value unsaved")
        failure = block(body, "if (!saved)")
        for token in ("if (actual != previous)", "WriteSettingsBoolean(command.Key, previous);",
                      "actual = ReadSettingsBoolean(command.Key);", "rolledBack"):
            if token not in failure:
                issues.append(f"save failure rollback missing `{token}`")
        if body.count("catch (Exception exception)") < 2:
            issues.append("command must handle save and rollback exceptions")
        if "OnPropertyChanged(nameof(SettingsSnapshot));" not in body:
            issues.append("command must publish the updated settings snapshot")

        key_map = method_from_source(vm_source, "TryGetSettingKey")
        for prop, _ in GENERAL_BOOLEAN_SETTINGS:
            if f"case nameof({boolean_owner(prop)}.{prop}):" not in key_map:
                issues.append(f"property watch missing `{prop}`")

        changed = method_from_source(vm_source, "OnSettingsBooleanPropertyChanged")
        cs.require_in_order(
            changed,
            "if (!TryGetSettingKey(args.PropertyName, out var key)) return;",
            "if (isRdpSetting ? !ReferenceEquals(sender, Config.Rdp) : !ReferenceEquals(sender, Config)) return;",
            "lock (_settingsBooleanGate)",
            "_settingsBooleanRevisions[index]++;",
            "_settingsBooleanRequestIds[index] = ;",
            "Post(() => OnPropertyChanged(nameof(SettingsSnapshot)));",
            where="external settings change notification")
        lock_body = block(changed, "lock (_settingsBooleanGate)")
        if "Post(" in lock_body or "OnPropertyChanged" in lock_body:
            issues.append("external settings notification must run outside the revision lock")
    except (AssertionError, ValueError) as error:
        issues.append(str(error))
    return issues


class PageLifecycleChecks(unittest.TestCase):
    def test_tasks_normal_page_rebinds_and_detaches_named_handlers(self):
        ctor = method("TaskWorkspacePage.xaml", "TaskWorkspacePage")
        enter = block(ctor, "Loaded += (_, _) =>")
        leave = block(ctor, "Unloaded += (_, _) =>")
        check_subscriptions(enter, leave, [("VM.SessionsChanged", "OnSessionsChanged")])
        self.assertIn("_form.SetLibraryActive(true);", enter)
        self.assertIn("_form.SetLibraryActive(false);", leave)
        detached = source_method(cs.VIEWS / "TaskEditorControl.LibraryEditor.cs", "SetLibraryActive")
        cs.require_in_order(detached, "_loadGeneration++;", "_isPageLoaded = active;", "if (!active) _scriptTransfer?.Cancel();", where="editor detach")
        self.assertNotIn("CreateLegacyTaskSession", ctor)

    def test_tasks_vm_callbacks_dispatch_then_check_page_before_ui(self):
        body = method("TaskWorkspacePage.xaml", "OnSessionsChanged")
        background = block(body, "if (!DispatcherQueue.HasThreadAccess)")
        self.assertIn("DispatcherQueue.TryEnqueue(() =>", background)
        self.assertIn("if (generation == _loadGeneration && IsLoaded) OnSessionsChanged(sender, args);", background)
        self.assertTrue(background.endswith("return;"))
        cs.require_in_order(body, "var generation = _loadGeneration;", "if (!DispatcherQueue.HasThreadAccess)", "if (generation != _loadGeneration || !IsLoaded", "VM.ReadCalendar()", "RenderPage();", where="library session callback")

    def test_toggle_dispatch_rejection_and_failed_batch_restore_controls(self):
        page = cs.read_text(cs.VIEWS / "DailyOrchestrationPage.Channels.cs")
        self.assertIn("!CanSetEnabled(queue.Entries, row.EntryIndex, next)", page)
        self.assertIn("CalendarEntryRules", page)
        editor = cs.read_text(cs.APP / "Models/CalendarEntryRules.cs")
        self.assertIn("CanSetEnabled", editor)
        self.assertIn("WaitTimings.IsBeforeConnect", editor)
        self.assertNotIn("ApplyTaskToggles", page)
        # Existing save failures must retain the editable draft, never swap a normalized disk read over it.
        save = method("DailyOrchestrationPage.xaml", "SaveAsync")
        guard = "if (!IsLoaded || generation != _loadGeneration || !ReferenceEquals(editor, _editor)) return false;"
        cs.require_in_order(save, "var editor = _editor;", "var generation = _loadGeneration;",
                            "await VM.SaveCalendarAsync(_editor);", guard, "_document = editor.Document;",
                            "Render();", "if (!Dirty)", where="calendar save")
        failed = block(save, "catch (Exception error)")
        cs.require_in_order(failed, guard, "_document = _editor.Document;", "Render();", "return false;",
                            where="calendar save failure keeps draft")
        self.assertNotRegex(failed, r"\b_editor\s*=(?!=)")
        self.assertNotIn("_editor.Save();", save)

    def test_settings_rebinds_and_cancels_section_animation_and_theme_hint(self):
        ctor = method("SettingsPage.xaml", "SettingsPage")
        enter = block(ctor, "Loaded += async (_, _) =>")
        leave = block(ctor, "Unloaded += (_, __) =>")
        check_subscriptions(enter, leave, [
            ("VM.PropertyChanged", "OnReadinessPropertyChanged"),
            ("VM.McpDisplayPreferencesChanged", "OnMcpDisplayPreferencesChanged"),
            ("App.PageModels.Adaptations.Changed", "OnScriptAdaptationChanged"),
        ])
        cs.require_in_order(enter, "_unloaded = false;", "_updating = false;", "SetUpdateBusy(false);",
                            "GitHubTokenSaveButton.IsEnabled = GitHubTokenClearButton.IsEnabled = true;",
                            "RenderHostUpdate();", where="settings rebind")
        for cleanup in ("CancelSectionAnimation();", "_themeHintCts?.Cancel();",
                        "VM.PropertyChanged -= OnReadinessPropertyChanged;",
                        "GlassEffectSettings.LevelChanged -= SyncCardGlassFromExternal;",
                        "++_tokenActionSeq;"):
            cs.require_in_order(leave, "_unloaded = true;", cleanup, where="settings unload")
        sync = block(enter, "RunOnUi(queue, () =>")
        cs.require_in_order(sync, "if (_unloaded) return;", "if (generation != _loadGeneration) return;",
                            "SyncWatchdogSnapshotStatus();", where="current load watchdog snapshot")
        snapshot = method("SettingsPage.xaml", "SyncWatchdogSnapshotStatus")
        cs.require_in_order(snapshot, "_syncingHangDump = true;", "SettingsMaintenanceCommands.ReadWatchdog();",
                            "HangDumpToggle.IsOn = snapshot.Enabled;", "HangDumpStatus.Text = snapshot.Enabled", "finally",
                            where="actual watchdog readback")

    def test_password_policy_page_delegates_command_and_renders_in_current_generation(self):
        view = ET.parse(cs.VIEWS / "SettingsPage.xaml")
        switches = view.findall(f".//{{*}}ToggleSwitch[@{cs.XAML_NAME}='ChannelPasswordPolicySwitch']")
        self.assertEqual(len(switches), 1)
        switch = switches[0]
        self.assertEqual(switch.get("Toggled"), "OnChannelPasswordPolicyToggled")
        self.assertIsNone(switch.get("IsOn"), "Mutable config binding must not submit an implicit toggle")
        entry = method("SettingsPage.xaml", switch.get("Toggled"))
        self.assertIn("SubmitSpecialSettingAsync(sender, SpecialSettingKey.ChannelPasswordNeverExpires)", entry)
        handler = method("SettingsPage.xaml", "SubmitSpecialSettingAsync")
        self.assertEqual([], account_policy_page_issues(handler))
        cs.require_in_order(handler, "var generation = _loadGeneration;", "if (!IsCurrentLoad(generation)) return;",
                             "_specialDisplayed[(int)key]", "displayed.Revision", "toggle.IsEnabled = false;",
                             "result = await VM.ApplySpecialSettingAsync(command).ConfigureAwait(false);",
                             "RunOnUi(DispatcherQueue, () =>", where="account policy page")
        finish = handler.split("RunOnUi(DispatcherQueue, () =>")[-1]
        cs.require_in_order(finish, "if (!IsCurrentLoad(generation)) return;", "SyncSpecialSettings();",
                             "var actual = VM.CaptureSpecialSetting(key);",
                             "actual.Revision != result.Snapshot.Revision", "if (!result.Saved || !result.Applied)",
                             "!result.SystemAligned", where="account policy page result")
        vm = source_method(cs.APP / "ViewModels" / "MainViewModel.SpecialSettings.cs", "ApplySpecialSettingAsync")
        self.assertIn("ApplyChannelPasswordPolicyToggleAsync(command.Value, command.RequestId, () => IsCurrentSpecialCommand(command, ownedRevision))", vm)

    def test_password_policy_command_execution_and_save_failure_use_real_results(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        body = source_method(vm_path, "ApplyChannelPasswordPolicyToggleAsync")
        self.assertEqual([], account_policy_command_issues(body))
        self.assertNotIn("_loadGeneration", body,
                         "VM command must complete independently of the page loading generation")

        execution_failure = block(body, "if (!applied.AllOk)")
        self.assertNotIn("TrySaveChannelPasswordNeverExpires", execution_failure)
        self.assertIn("TryRollbackChannelPasswordPolicyAsync(accounts, currentPolicy, correlation)", execution_failure)
        self.assertIn("return new(false, false, partialRollback, aligned, currentPolicy, applied.Summary, applied.Changed,",
                      execution_failure)

        saved = block(body, "if (saved)")
        self.assertIn("return new(true, true, false, true, actual, applied.Summary, applied.Changed", saved)
        failure_tail = body[body.index("if (saved)"):]
        self.assertIn("var needsRollback = actual != neverExpires && accounts.Count > 0;", failure_tail)
        self.assertIn("TryRollbackChannelPasswordPolicyAsync(accounts, actual, correlation)", failure_tail)
        self.assertIn("var rolledBack = needsRollback && rollbackOk;", failure_tail)
        self.assertIn("var systemAligned = !needsRollback || rollbackOk;", failure_tail)
        self.assertIn("return new(true, false, rolledBack, systemAligned, actual, applied.Summary, applied.Changed,",
                      failure_tail)

    def test_password_policy_rejects_virtual_success_variants(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        body = source_method(vm_path, "ApplyChannelPasswordPolicyToggleAsync")
        self.assertEqual([], account_policy_command_issues(body))

        virtual_saved = body.replace(
            "saved = TrySaveChannelPasswordNeverExpires(neverExpires, correlation);",
            "saved = true;", 1)
        self.assertTrue(account_policy_command_issues(virtual_saved),
                        "virtual success must fail the account policy contract")
        virtual_actual = body.replace(
            "actual = RdpSettings.ChannelPasswordNeverExpires;",
            "actual = neverExpires;", 1)
        self.assertTrue(account_policy_command_issues(virtual_actual),
                        "synthesized config state must fail the account policy contract")

    def test_password_policy_unload_reload_only_gates_page_rendering(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        command = source_method(vm_path, "ApplyChannelPasswordPolicyToggleAsync")
        self.assertNotIn("_loadGeneration", command)
        self.assertNotIn("IsCurrentLoad", command)
        cs.require_in_order(
            command,
            "if (!applied.AllOk)",
            "return new(false, false, partialRollback, aligned, currentPolicy, applied.Summary, applied.Changed,",
            "await RunOnUiThreadAsync(() =>",
            "saved = TrySaveChannelPasswordNeverExpires(neverExpires, correlation);",
            "actual = RdpSettings.ChannelPasswordNeverExpires;",
            "if (saved)",
            "var needsRollback = actual != neverExpires && accounts.Count > 0;",
            "TryRollbackChannelPasswordPolicyAsync(accounts, actual, correlation)",
            where="unload/reload VM completion")

        handler = method("SettingsPage.xaml", "SubmitSpecialSettingAsync")
        self.assertEqual([], account_policy_page_issues(handler))
        self.assertIn("private bool IsCurrentLoad(long generation) => !_unloaded && generation == _loadGeneration;",
                      code(cs.read_text(cs.VIEWS / "SettingsPage.xaml.cs")))
        stale_ui = handler.replace(
            "RunOnUi(DispatcherQueue, () => { if (!IsCurrentLoad(generation)) return;",
            "RunOnUi(DispatcherQueue, () => {", 1)
        self.assertTrue(account_policy_page_issues(stale_ui),
                        "stale page UI callback mutation must be rejected")
        missing_entry_guard = handler.replace(
            "var generation = _loadGeneration; if (!IsCurrentLoad(generation)) return;",
            "var generation = _loadGeneration;", 1)
        self.assertTrue(account_policy_page_issues(missing_entry_guard),
                        "page entry generation guard mutation must be rejected")

    def test_settings_toggle_restore_suppresses_reentry_and_preserves_outer_state(self):
        body = method("SettingsPage.xaml", "RestoreSettingToggle")
        cs.require_in_order(body, "var wasSyncing = _syncing;", "_syncing = true;", "try { toggle.IsOn = current; }",
                            where="settings rollback")
        self.assertIn("_syncing = wasSyncing;", block(body, "finally"))

    def test_general_boolean_settings_use_read_only_snapshot_and_vm_commands(self):
        xaml_path = cs.VIEWS / "SettingsPage.xaml"
        page_path = cs.VIEWS / "SettingsPage.xaml.cs"
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        self.assertEqual([], general_boolean_page_issues(
            cs.read_text(xaml_path), cs.read_text(page_path)))
        self.assertEqual([], general_boolean_command_issues(cs.read_text(vm_path)))

    def test_general_boolean_vm_bindings_reject_missing_copied_or_swapped_mappings(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        source = cs.read_text(vm_path)
        properties = [prop for prop, _ in GENERAL_BOOLEAN_SETTINGS]

        def assert_rejected(label, mutated):
            issues = general_boolean_command_issues(mutated)
            self.assertTrue(issues, f"{label} must be rejected")

        assert_rejected("snapshot watch call removal", mutate_method(
            source, "CaptureSettingsReadOnlySnapshot", "EnsureSettingsBooleanWatch();", ""))
        assert_rejected("set command watch call removal", mutate_method(
            source, "SetSettingsBoolean", "EnsureSettingsBooleanWatch();", ""))
        assert_rejected("property watch subscription removal", mutate_method(
            source, "EnsureSettingsBooleanWatch",
            "Config.PropertyChanged += OnSettingsBooleanPropertyChanged;", ""))
        assert_rejected("RDP property watch removal", mutate_method(
            source, "EnsureSettingsBooleanWatch",
            "Config.Rdp.PropertyChanged += OnSettingsBooleanPropertyChanged;", ""))
        assert_rejected("notification property watch owner guard removal", mutate_method(
            source, "OnSettingsBooleanPropertyChanged",
            "if (isRdpSetting ? !ReferenceEquals(sender, Config.Rdp) : !ReferenceEquals(sender, Config)) return;", ""))
        assert_rejected("property watch duplicate-subscription guard removal", mutate_method(
            source, "EnsureSettingsBooleanWatch",
            "if (_settingsBooleanWatchAttached != 0) return;", ""))

        for label, method, old, new in (
                ("snapshot bool ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "CaptureSettingsReadOnlySnapshot",
                 "Config.ShutdownAfterDone", "Config.TrimWorkingSetOnIdle"),
                ("snapshot revision ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "CaptureSettingsReadOnlySnapshot",
                 "_settingsBooleanRevisions[(int)SettingKey.ShutdownAfterDone]",
                 "_settingsBooleanRevisions[(int)SettingKey.TrimWorkingSetOnIdle]"),
                ("snapshot request id ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "CaptureSettingsReadOnlySnapshot",
                 "_settingsBooleanRequestIds[(int)SettingKey.ShutdownAfterDone]",
                 "_settingsBooleanRequestIds[(int)SettingKey.TrimWorkingSetOnIdle]"),
                ("watch ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "TryGetSettingKey",
                 "case nameof(AppConfig.ShutdownAfterDone): key = SettingKey.ShutdownAfterDone; return true;",
                 "case nameof(AppConfig.ShutdownAfterDone): key = SettingKey.TrimWorkingSetOnIdle; return true;"),
                ("read ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "ReadSettingsBoolean",
                 "SettingKey.ShutdownAfterDone => Config.ShutdownAfterDone",
                 "SettingKey.ShutdownAfterDone => Config.TrimWorkingSetOnIdle"),
                ("write ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "WriteSettingsBoolean",
                 "case SettingKey.ShutdownAfterDone: Config.ShutdownAfterDone = value; return;",
                 "case SettingKey.ShutdownAfterDone: Config.TrimWorkingSetOnIdle = value; return;"),
                ("operation ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "SettingsBooleanOperation",
                 'SettingKey.ShutdownAfterDone => "settings.shutdown-after-done"',
                 'SettingKey.ShutdownAfterDone => "settings.trim-working-set-on-idle"')):
            with self.subTest(mapping=label):
                assert_rejected(label, mutate_method(source, method, old, new))

        for index, prop in enumerate(properties):
            other = properties[(index + 1) % len(properties)]
            with self.subTest(mapping="TryGetSettingKey", property=prop):
                assert_rejected(f"TryGetSettingKey {prop} -> {other}", mutate_method(
                    source,
                    "TryGetSettingKey",
                    f"case nameof({boolean_owner(prop)}.{prop}): key = SettingKey.{prop}; return true;",
                    f"case nameof({boolean_owner(prop)}.{prop}): key = SettingKey.{other}; return true;"))
            with self.subTest(mapping="ReadSettingsBoolean", property=prop):
                assert_rejected(f"ReadSettingsBoolean {prop} -> {other}", mutate_method(
                    source,
                    "ReadSettingsBoolean",
                    f"SettingKey.{prop} => {boolean_config(prop)}",
                    f"SettingKey.{prop} => {boolean_config(other)}"))
            with self.subTest(mapping="WriteSettingsBoolean", property=prop):
                assert_rejected(f"WriteSettingsBoolean {prop} -> {other}", mutate_method(
                    source,
                    "WriteSettingsBoolean",
                    f"case SettingKey.{prop}: {boolean_config(prop)} = value; return;",
                    f"case SettingKey.{prop}: {boolean_config(other)} = value; return;"))
            with self.subTest(mapping="SettingsBooleanOperation", property=prop):
                assert_rejected(f"SettingsBooleanOperation {prop} -> {other}", mutate_method(
                    source,
                    "SettingsBooleanOperation",
                    f'SettingKey.{prop} => "{GENERAL_BOOLEAN_OPERATIONS[prop]}"',
                    f'SettingKey.{prop} => "{GENERAL_BOOLEAN_OPERATIONS[other]}"'))
            with self.subTest(mapping="snapshot field", property=prop):
                assert_rejected(f"snapshot constructor {prop} -> {other}", mutate_method(
                    source,
                    "CaptureSettingsReadOnlySnapshot",
                    boolean_config(prop),
                    boolean_config(other)))

        assert_rejected("snapshot bool swap", mutate_method(
            source,
            "CaptureSettingsReadOnlySnapshot",
            "return new( Config.ShutdownAfterDone, Config.AutoExitAfterDone,",
            "return new( Config.AutoExitAfterDone, Config.ShutdownAfterDone,"))
        assert_rejected("copied config read mapping", mutate_method(
            source,
            "ReadSettingsBoolean",
            "SettingKey.AutoExitAfterDone => Config.AutoExitAfterDone",
            "SettingKey.AutoExitAfterDone => Config.ShutdownAfterDone"))
        assert_rejected("copied config write mapping", mutate_method(
            source,
            "WriteSettingsBoolean",
            "case SettingKey.AutoExitAfterDone: Config.AutoExitAfterDone = value; return;",
            "case SettingKey.AutoExitAfterDone: Config.ShutdownAfterDone = value; return;"))
        assert_rejected("missing config property case", mutate_method(
            source,
            "TryGetSettingKey",
            "case nameof(AppConfig.AutoExitAfterDone): key = SettingKey.AutoExitAfterDone; return true;",
            ""))
        assert_rejected("copied config property case", mutate_method(
            source,
            "TryGetSettingKey",
            "case nameof(AppConfig.AutoExitAfterDone): key = SettingKey.AutoExitAfterDone; return true;",
            "case nameof(AppConfig.AutoExitAfterDone): key = SettingKey.ShutdownAfterDone; return true;"))
        assert_rejected("missing config write case", mutate_method(
            source,
            "WriteSettingsBoolean",
            "case SettingKey.AutoExitAfterDone: Config.AutoExitAfterDone = value; return;",
            ""))

    def test_general_boolean_page_and_switch_bindings_reject_wrong_mappings(self):
        xaml_path = cs.VIEWS / "SettingsPage.xaml"
        page_path = cs.VIEWS / "SettingsPage.xaml.cs"
        xaml = cs.read_text(xaml_path)
        page = cs.read_text(page_path)
        properties = [prop for prop, _ in GENERAL_BOOLEAN_SETTINGS]

        def assert_rejected(label, mutated_xaml, mutated_page):
            issues = general_boolean_page_issues(mutated_xaml, mutated_page)
            self.assertTrue(issues, f"{label} must be rejected")

        assert_rejected(
            "AutoExitAfterDoneSwitch -> SettingKey.ShutdownAfterDone",
            xaml,
            mutate_method(
                page,
                "GeneralBooleanSettingKeyFor",
                '"AutoExitAfterDoneSwitch" => SettingKey.AutoExitAfterDone',
                '"AutoExitAfterDoneSwitch" => SettingKey.ShutdownAfterDone'))

        for label, method, old, new in (
                ("ShutdownAfterDoneSwitch -> SettingKey.TrimWorkingSetOnIdle",
                 "GeneralBooleanSettingKeyFor",
                 '"ShutdownAfterDoneSwitch" => SettingKey.ShutdownAfterDone',
                 '"ShutdownAfterDoneSwitch" => SettingKey.TrimWorkingSetOnIdle'),
                ("page snapshot ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "ReadGeneralBooleanSetting",
                 "SettingKey.ShutdownAfterDone => snapshot.ShutdownAfterDone",
                 "SettingKey.ShutdownAfterDone => snapshot.TrimWorkingSetOnIdle"),
                ("page revision ShutdownAfterDone -> TrimWorkingSetOnIdle",
                 "ReadGeneralBooleanSettingRevision",
                 "SettingKey.ShutdownAfterDone => snapshot.ShutdownAfterDoneRevision",
                 "SettingKey.ShutdownAfterDone => snapshot.TrimWorkingSetOnIdleRevision"),
                ("page toggle ShutdownAfterDone -> TrimWorkingSetOnIdleSwitch",
                 "GeneralBooleanSettingToggle",
                 "SettingKey.ShutdownAfterDone => ShutdownAfterDoneSwitch",
                 "SettingKey.ShutdownAfterDone => TrimWorkingSetOnIdleSwitch")):
            with self.subTest(mapping=label):
                assert_rejected(label, xaml, mutate_method(page, method, old, new))
        assert_rejected(
            "XAML ShutdownAfterDoneSwitch -> TrimWorkingSetOnIdle",
            xaml.replace(
                'Tag="ShutdownAfterDone"', 'Tag="TrimWorkingSetOnIdle"', 1),
            page)

        for index, (prop, control) in enumerate(GENERAL_BOOLEAN_SETTINGS):
            other_prop, other_control = GENERAL_BOOLEAN_SETTINGS[
                (index + 1) % len(GENERAL_BOOLEAN_SETTINGS)]
            with self.subTest(mapping="GeneralBooleanSettingKeyFor", switch=control):
                assert_rejected(
                    f"{control} -> {other_prop}",
                    xaml,
                    mutate_method(
                        page,
                        "GeneralBooleanSettingKeyFor",
                        f'"{control}" => SettingKey.{prop}',
                        f'"{control}" => SettingKey.{other_prop}'))
            with self.subTest(mapping="ReadGeneralBooleanSetting", property=prop):
                assert_rejected(
                    f"ReadGeneralBooleanSetting {prop} -> {other_prop}",
                    xaml,
                    mutate_method(
                        page,
                        "ReadGeneralBooleanSetting",
                        f"SettingKey.{prop} => snapshot.{prop}",
                        f"SettingKey.{prop} => snapshot.{other_prop}"))
            with self.subTest(mapping="ReadGeneralBooleanSettingRevision", property=prop):
                assert_rejected(
                    f"ReadGeneralBooleanSettingRevision {prop} -> {other_prop}",
                    xaml,
                    mutate_method(
                        page,
                        "ReadGeneralBooleanSettingRevision",
                        f"SettingKey.{prop} => snapshot.{prop}Revision",
                        f"SettingKey.{prop} => snapshot.{other_prop}Revision"))
            with self.subTest(mapping="GeneralBooleanSettingToggle", property=prop):
                assert_rejected(
                    f"GeneralBooleanSettingToggle {prop} -> {other_control}",
                    xaml,
                    mutate_method(
                        page,
                        "GeneralBooleanSettingToggle",
                        f"SettingKey.{prop} => {control}",
                        f"SettingKey.{prop} => {other_control}"))

        assert_rejected(
            "copied switch key mapping",
            xaml,
            mutate_method(
                page,
                "GeneralBooleanSettingKeyFor",
                '"AutoExitAfterDoneSwitch" => SettingKey.AutoExitAfterDone',
                '"ShutdownAfterDoneSwitch" => SettingKey.AutoExitAfterDone'))
        assert_rejected(
            "copied page snapshot mapping",
            xaml,
            mutate_method(
                page,
                "ReadGeneralBooleanSetting",
                "SettingKey.AutoExitAfterDone => snapshot.AutoExitAfterDone",
                "SettingKey.AutoExitAfterDone => snapshot.ShutdownAfterDone"))
        assert_rejected(
            "missing page revision mapping",
            xaml,
            mutate_method(
                page,
                "ReadGeneralBooleanSettingRevision",
                "SettingKey.AutoExitAfterDone => snapshot.AutoExitAfterDoneRevision,",
                ""))
        assert_rejected(
            "swapped page toggle mapping",
            xaml,
            mutate_method(
                page,
                "GeneralBooleanSettingToggle",
                "SettingKey.ShutdownAfterDone => ShutdownAfterDoneSwitch, "
                "SettingKey.AutoExitAfterDone => AutoExitAfterDoneSwitch",
                "SettingKey.ShutdownAfterDone => AutoExitAfterDoneSwitch, "
                "SettingKey.AutoExitAfterDone => ShutdownAfterDoneSwitch"))
        assert_rejected(
            "XAML switch property copy",
            xaml.replace(
                'Tag="AutoExitAfterDone"', 'Tag="ShutdownAfterDone"', 1),
            page)
        assert_rejected(
            "XAML switch property swap",
            xaml.replace(
                'Tag="ShutdownAfterDone"', 'Tag="__swap__"', 1).replace(
                'Tag="AutoExitAfterDone"', 'Tag="ShutdownAfterDone"', 1).replace(
                'Tag="__swap__"', 'Tag="AutoExitAfterDone"', 1),
            page)
        assert_rejected(
            "handler loses switch-to-key resolution",
            xaml,
            mutate_method(
                page,
                "OnGeneralBooleanSettingToggled",
                "GeneralBooleanSettingKeyFor(toggle) is not { } key",
                "true"))

    def test_general_boolean_page_rejects_two_way_direct_write_and_late_mutations(self):
        xaml_path = cs.VIEWS / "SettingsPage.xaml"
        page_path = cs.VIEWS / "SettingsPage.xaml.cs"
        xaml = cs.read_text(xaml_path)
        page = cs.read_text(page_path)
        self.assertEqual([], general_boolean_page_issues(xaml, page))

        two_way = xaml.replace(
            'Tag="ShutdownAfterDone"', 'Tag="ShutdownAfterDone" IsOn="{x:Bind VM.SettingsSnapshot.ShutdownAfterDone, Mode=TwoWay}"', 1)
        self.assertTrue(general_boolean_page_issues(two_way, page),
                        "TwoWay snapshot binding back to mutable config must fail")

        legacy_two_way = xaml.replace(
            'Tag="ShutdownAfterDone"', 'Tag="ShutdownAfterDone" IsOn="{x:Bind VM.Config.ShutdownAfterDone, Mode=TwoWay}"', 1)
        self.assertTrue(general_boolean_page_issues(legacy_two_way, page),
                        "legacy TwoWay VM.Config binding must fail")

        direct = page.replace(
            "var requested = toggle.IsOn;",
            "var requested = toggle.IsOn; VM.Config.ShutdownAfterDone = requested;", 1)
        self.assertTrue(general_boolean_page_issues(xaml, direct),
                        "direct mutable config write must fail")

        no_restore = mutate_method(page, "SubmitGeneralBooleanSetting",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);", "")
        self.assertTrue(general_boolean_page_issues(xaml, no_restore),
                        "missing save-failure rollback must fail")

        nested_restore = mutate_method(page, "SubmitGeneralBooleanSetting",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);",
            "if (false) { ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true); }")
        self.assertTrue(general_boolean_page_issues(xaml, nested_restore),
                        "rollback that only runs on success must fail")

        recursive = page.replace(
            "if (_syncing || _syncingGeneralBooleanSettings || _unloaded || !IsLoaded ||",
            "if (_syncing || _unloaded || !IsLoaded ||", 1)
        self.assertTrue(general_boolean_page_issues(xaml, recursive),
                        "programmatic Toggled recursion guard must be required")

        unsuppressed = page.replace(
            "_syncingGeneralBooleanSettings = true;",
            "_syncingGeneralBooleanSettings = false;", 1)
        self.assertTrue(general_boolean_page_issues(xaml, unsuppressed),
                        "programmatic IsOn assignment must suppress Toggled")

        late_write = mutate_method(page, "SubmitGeneralBooleanSetting",
            "var result = await Preferences.SetSettingsBooleanAsync(command); if (!IsCurrentLoad(generation)) return;",
            "var result = await Preferences.SetSettingsBooleanAsync(command);")
        self.assertTrue(general_boolean_page_issues(xaml, late_write),
                        "stale unloaded callback writing controls must fail")

        dispatch = "if (!queue.TryEnqueue(() => SubmitGeneralBooleanSetting(command, generation, toggle)))"
        for call in ("Preferences.SetSettingsBoolean(command);", "_ = Preferences.SetSettingsBooleanAsync(command);"):
            dispatch_bypass = mutate_method(page, "OnGeneralBooleanSettingToggled", dispatch, call + " " + dispatch)
            self.assertIn("toggle handler must not submit the VM command directly",
                          general_boolean_page_issues(xaml, dispatch_bypass))

        skipped_pending = mutate_method(page, "OnReadinessPropertyChanged",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot);")
        self.assertTrue(general_boolean_page_issues(xaml, skipped_pending),
                        "external refresh must not overwrite a pending user toggle")
        reload_pending = mutate_method(page, "SyncSettingsSnapshot",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);",
            "ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot);")
        self.assertIn("reload must apply the read-only snapshot without overwriting pending commands",
                      general_boolean_page_issues(xaml, reload_pending))

        no_pending_guard = page.replace(
            "if (_generalBooleanPendingCommands[index] > 0)",
            "if (false)", 1)
        self.assertTrue(general_boolean_page_issues(xaml, no_pending_guard),
                        "programmatic snapshot updates must respect pending commands")

        stale_submit = mutate_method(page, "SubmitGeneralBooleanSetting",
            "{ if (!IsCurrentLoad(generation)) return; try {", "{ try {")
        self.assertTrue(general_boolean_page_issues(xaml, stale_submit),
                        "a stale unloaded request must not write configuration")
        stale_display = mutate_method(page, "OnGeneralBooleanSettingToggled",
            "if (_generalBooleanDisplayed[index] is not { } snapshot) return;",
            "var snapshot = Preferences.SettingsSnapshot;")
        self.assertTrue(general_boolean_page_issues(xaml, stale_display),
                        "a toggle must submit the revision actually displayed to the user")

        no_release = mutate_method(page, "SubmitGeneralBooleanSetting", "ReleaseGeneralBooleanCommand(command.Key);", "")
        self.assertTrue(general_boolean_page_issues(xaml, no_release),
                        "queued pending state must be released before applying the result")

        no_external_refresh = page.replace(
            "                    if (IsCurrentLoad(generation))\n"
            "                    {\n"
            "                        ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);\n"
            "                    }",
            "                    if (true)\n"
            "                    {\n"
            "                        ApplyGeneralBooleanSettings(Preferences.SettingsSnapshot, skipPendingCommands: true);\n"
            "                    }", 1)
        self.assertTrue(general_boolean_page_issues(xaml, no_external_refresh),
                        "stale external snapshot callbacks must be rejected")

    def test_general_boolean_command_rejects_stale_revision_and_mutable_payload(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        source = cs.read_text(vm_path)

        stale_guard = source.replace(
            "if (command.ExpectedRevision != currentRevision)",
            "if (false && command.ExpectedRevision != currentRevision)", 1)
        self.assertTrue(general_boolean_command_issues(stale_guard),
                        "old request overwriting a newer revision must fail")

        mutable_payload = source.replace(
            "SettingKey Key,\n    bool Value,\n    long ExpectedRevision,",
            "AppConfig Config,\n    bool Value,\n    long ExpectedRevision,", 1)
        self.assertNotEqual(source, mutable_payload)
        self.assertTrue(general_boolean_command_issues(mutable_payload),
                        "command carrying mutable config must fail")

        no_rollback = source.replace(
            "() => WriteSettingsBoolean(command.Key, previous));",
            "() => { });", 1)
        self.assertTrue(general_boolean_command_issues(no_rollback),
                        "save failure without old-value rollback must fail")

        no_failure_restore = source.replace(
            "WriteSettingsBoolean(command.Key, previous);\n                        actual = ReadSettingsBoolean(command.Key);",
            "actual = ReadSettingsBoolean(command.Key);", 1)
        self.assertTrue(general_boolean_command_issues(no_failure_restore),
                        "save failure leaving the requested value must fail")

        no_publish = source.replace(
            "        Post(() => OnPropertyChanged(nameof(SettingsSnapshot)));", "", 1)
        self.assertTrue(general_boolean_command_issues(no_publish),
                        "external config change without a snapshot notification must fail")

        locked_notify = source.replace(
            "            _settingsBooleanRequestIds[index] = \"\";\n"
            "        }\n\n"
            "        Post(() => OnPropertyChanged(nameof(SettingsSnapshot)));",
            "            _settingsBooleanRequestIds[index] = \"\";\n"
            "            Post(() => OnPropertyChanged(nameof(SettingsSnapshot)));\n"
            "        }", 1)
        self.assertTrue(general_boolean_command_issues(locked_notify),
                        "snapshot notification inside the revision lock must fail")

    def test_general_boolean_request_ids_reject_null_initializers(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        source = cs.read_text(vm_path)
        initializer = re.search(
            r"(\bstring\s*\[\]\s+_settingsBooleanRequestIds\s*=\s*)([^;]+)(;)",
            source,
        )
        self.assertIsNotNone(initializer)
        start, end = initializer.span(2)
        for label, replacement in (
                ("null-filled string array", "new string[6]"),
                ("explicit null element", '["", "", "", "", "", null]')):
            with self.subTest(case=label):
                mutated = source[:start] + replacement + source[end:]
                self.assertTrue(general_boolean_command_issues(mutated),
                                f"{label} RequestId initialization must fail")

        scalar = re.search(
            r"(\bstring\s+_settingsBooleanRequestId\s*=\s*)([^;]+)(;)",
            source,
        )
        self.assertIsNotNone(scalar)
        start, end = scalar.span(2)
        mutated = source[:start] + "null" + source[end:]
        self.assertTrue(general_boolean_command_issues(mutated),
                        "null scalar RequestId initialization must fail")

    def test_settings_dispatch_logs_rejection_without_running_callback_inline(self):
        body = method("SettingsPage.xaml", "RunOnUi")
        enqueue = "if (!queue.TryEnqueue(() => SafeUiInvoke(action, correlation)))"
        cs.require_in_order(body, "queue.HasThreadAccess)", "SafeUiInvoke(action, correlation);", "return;",
                            enqueue, "FailureLog.Write(", where="settings dispatch")
        rejected = body.split(enqueue, 1)[1]
        self.assertNotIn("SafeUiInvoke(", rejected)
        self.assertNotIn("action(", rejected)

    def test_hang_dump_finally_reads_back_actual_state_on_dispatcher(self):
        handler = method("SettingsPage.xaml", "OnHangDumpToggled")
        cs.require_in_order(handler, "var queue = DispatcherQueue;", "toggle.IsEnabled = false;",
                            "await SettingsMaintenanceCommands.SetWatchdogEnabledAsync(", "catch (Exception ex)", "finally",
                            where="hang dump toggle")
        finish = block(block(handler, "finally"), "RunOnUi(queue, () =>")
        cs.require_in_order(finish, "_syncingHangDump = true;", "try { toggle.IsOn = SettingsMaintenanceCommands.ReadWatchdog().Enabled; }",
                            "finally", where="hang dump readback")
        unlock = block(finish, "finally")
        self.assertIn("_syncingHangDump = false;", unlock)
        self.assertIn("SyncMaintenanceBusyControls();", unlock)
        self.assertIn("lease.Dispose();", block(handler, "finally"))
        self.assertIn("!lease.IsLatest || SettingsMaintenanceCommands.IsBusy(MaintenanceAction.Watchdog)", finish)
        maintenance = code(cs.read_text(cs.APP / "Application/Configuration/SettingsMaintenanceCommands.cs"))
        self.assertIn("new(DiagnosticWatchdog.IsEnabled, DiagnosticWatchdog.DefaultEnabled)", maintenance)
        self.assertIn("return DiagnosticWatchdog.SetEnabledAsync(enabled, window);", maintenance)

    def test_window_menu_dispatch_rejection_releases_queued_flag(self):
        body = method("MainWindow.xaml", "RebuildChannelMenuItems")
        background = block(body, "if (!DispatcherQueue.HasThreadAccess)")
        self.assertIn("QueueWindowEvent(RebuildChannelMenuItems);", background)
        self.assertTrue(background.endswith("return;"))
        dispatch = "if (!DispatcherQueue.TryEnqueue(() =>"
        cs.require_in_order(body, background, "if (_menuRebuildQueued)", "_menuRebuildQueued = true;", dispatch,
                            where="menu dispatch")
        callback = block(body, dispatch)
        cs.require_in_order(callback, "_menuRebuildQueued = false;", "RebuildChannelMenuItemsCore();",
                            where="queued menu update")
        rejected = block(body, dispatch + " { " + callback + " }))")
        self.assertIn("_menuRebuildQueued = false;", rejected)
        self.assertIn("FailureLog.Write(", rejected)
        self.assertNotIn("RebuildChannelMenuItemsCore();", rejected)

    def test_deferred_menu_and_notification_reject_stale_pages(self):
        def check(body, target, operation):
            cs.require_in_order(body, "var page = ContentFrame.Content;", "var tag = _currentTag;",
                                "QueueWindowEvent(() =>", where="capture navigation before dispatch")
            callback = block(body, "QueueWindowEvent(() =>")
            cs.require_in_order(callback, "tag != _currentTag || !ReferenceEquals(page, ContentFrame.Content) || "
                                f"!{target}.IsLoaded) return;", operation, where="deferred page guard")
            self.assertEqual(body.count(operation), 1)

        for name, target, operation in (("ToggleChannelMenu", "parent", "parent.IsExpanded = !wasExpanded;"),
                                        ("OnNotificationClicked", "NotifyButton", "NotifyButton.Focus(")):
            with self.subTest(name=name):
                body = method("MainWindow.xaml", name)
                check(body, target, operation)
                for guard in ("tag != _currentTag || ", "!ReferenceEquals(page, ContentFrame.Content) || ",
                              f"!{target}.IsLoaded"):
                    with self.assertRaisesRegex(AssertionError, "deferred page guard"):
                        check(body.replace(guard, "false" if guard.endswith("IsLoaded") else "", 1), target, operation)
        focus = method("MainWindow.xaml", "OnNotificationClicked")
        cs.require_in_order(focus, "var page = ContentFrame.Content;", "await NotificationDetailsView.ShowDialogAsync(",
                            "QueueWindowEvent(() =>", "if (_hiddenToTray ||", "NotifyButton.Focus(", where="return focus")

    def test_window_timers_stop_on_close(self):
        closed = block(method("MainWindow.xaml", "MainWindow"), "Closed += (_, _) =>")
        for timer in ("_placementSaveTimer.Stop();", "_stopTimeoutTimer?.Stop();", "_channelFlyoutTimer?.Stop();",
                      "_autoExitTimer?.Stop();", "_sideStatusTimer?.Stop();", "_errorBadgeFlashTimer?.Stop();"):
            cs.require_in_order(closed, "_windowSubscriptionsClosed = true;", timer, where="window timers")

    def test_settings_script_check_handles_failure_and_only_refreshes_the_current_load(self):
        status = method("SettingsPage.xaml", "RefreshScriptAdaptationStatus")
        cs.require_in_order(status, "var updates = App.PageModels.Adaptations;", "CheckScriptAdaptationButton.IsEnabled = updates.CanCheck;",
                            "updates.Checking", "updates.LastResult", where="script update status")
        check = method("SettingsPage.xaml", "OnCheckScriptAdaptation")
        cs.require_in_order(check, "var generation = _loadGeneration;",
                            "if (!App.PageModels.Adaptations.CanCheck || !IsCurrentLoad(generation)) return;",
                            "await App.PageModels.Adaptations.CheckAsync();", "catch (Exception error)", "FailureLog.Write(",
                            "finally", where="script check result")
        finish = block(block(check, "finally"), "RunOnUi(queue, () =>")
        self.assertEqual(finish, "if (IsCurrentLoad(generation)) RefreshScriptAdaptationStatus();")
        changed = method("SettingsPage.xaml", "OnScriptAdaptationChanged")
        cs.require_in_order(changed, "var generation = _loadGeneration;", "RunOnUi(DispatcherQueue, () =>",
                            "if (IsCurrentLoad(generation)) RefreshScriptAdaptationStatus();", where="script update")

    def test_catalog_script_check_releases_subscription_even_on_cancel_or_failure(self):
        catalog = method("TaskEditorControl.ScriptCatalog", "ShowScriptCatalogAsync")
        changed = block(catalog, "void OnLibraryChanged(string correlation)")
        cs.require_in_order(changed, "if (!queue.TryEnqueue(() =>", "if (dialogOpen && IsCurrentPage(generation)) RefreshCatalog();",
                            "catch (Exception error)", "FailureLog.Write(", "})) FailureLog.Write(", where="catalog refresh")
        click = block(catalog, "updateAdaptation.Click += async (_, _) =>")
        cs.require_in_order(click, "if (!dialogOpen || !IsCurrentPage(generation) || !updateAdaptation.IsEnabled) return;",
                            "await App.PageModels.Adaptations.CheckAsync();", "catch (Exception error)", "FailureLog.Write(",
                            "finally { OnLibraryChanged(correlation); }", where="catalog update receipt")
        subscribe = "App.PageModels.Adaptations.Changed += OnLibraryChanged;"
        unsubscribe = "App.PageModels.Adaptations.Changed -= OnLibraryChanged;"
        self.assertEqual(catalog.count(subscribe), 1)
        self.assertEqual(catalog.count(unsubscribe), 1)
        cs.require_in_order(catalog, "dialog.Closed += (_, _) => { dialogOpen = false; }", subscribe,
                            "try { var result = await DialogHelper.ShowAsync(dialog);", "if (!IsCurrentPage(generation)) return;",
                            "catch (Exception ex)", "finally", where="catalog lifetime")
        cleanup = block(catalog.split(subscribe)[1], "finally")
        cs.require_in_order(cleanup, "dialogOpen = false;", unsubscribe, "_scriptCatalogOpen = false;", where="catalog cleanup")

    def test_channel_account_scan_checks_latest_request_and_loaded_control(self):
        scan = method("ChannelsPage.xaml", "LoadLocalUsersAsync")
        self.assertIn("++_localUserScanSequence;", method("ChannelsPage.xaml", "OnUnloaded"))
        self.assertNotIn("LocalUserDirectory.Scan(", code(cs.read_text(cs.VIEWS / "ChannelsPage.xaml.cs")))
        self.assertTrue(scan.startswith("{ var sequence = ++_localUserScanSequence; var details = await VM.InspectChannelsAsync(); "
                                        "if (sequence != _localUserScanSequence || !IsLoaded || !ChannelUserBox.IsLoaded) return;"))
        cs.require_in_order(scan, "_allLocalUsers = details?.Accounts?.ToList() ?? new();",
                            "_localUsers = _allLocalUsers.Where(a => a.Usable).ToList();",
                            "ApplyLocalUserItems();", "RefreshChannelUserHint();", where="account scan completion")

    def test_rdp_navigation_pairs_vm_handlers_and_checks_queued_callbacks(self):
        page = "RdpChannelPage.xaml"
        enter = method(page, "OnNavigatedTo")
        leave = method(page, "OnNavigatedFrom")
        check_subscriptions(enter, leave, [("VM.SurfaceRefreshRequested", "RefreshSurface")])
        cs.require_in_order(enter, "_pageAlive = true;", "++_pageGeneration;", "_refreshTimer.Tick += OnRefreshTick;",
                            "_refreshTimer.Start();", where="single surface activation")
        cs.require_in_order(leave, "_pageAlive = false;", "++_pageGeneration;", "_lifetime?.Cancel();",
                            "VM.SurfaceRefreshRequested -= RefreshSurface;", "_refreshTimer.Stop();",
                            "_refreshTimer.Tick -= OnRefreshTick;", "Cell0.Detach();", where="single surface detach")
        for name in ("RefreshSurface", "OnRefreshTick"):
            self.assertTrue(method(page, name).startswith("{ if (!_pageAlive) return;"))
        cs.require_in_order(method(page, "RefreshLogs"), "var generation = _pageGeneration;", "await VM.ReadChannelHistoryAsync(",
                            "if (!_pageAlive || generation != _pageGeneration || _renderedCommandId != batch) return;",
                            "Events.Clear();", where="single surface history")
        scroll = method(page, "ScrollExternalLogsToBottom")
        cs.require_in_order(scroll, "var generation = _pageGeneration;", "DispatcherQueue.TryEnqueue(() =>",
                            "if (!_pageAlive || generation != _pageGeneration || ExternalLogList is null) return;",
                            "ExternalLogList.ScrollIntoView(", where="deferred log scroll")

        page = "RdpMultiViewPage.xaml"
        self.assertIn("ActivateSurfaces();", method(page, "OnNavigatedTo"))
        self.assertIn("DeactivateSurfaces();", method(page, "OnNavigatedFrom"))
        enter = method(page, "ActivateSurfaces")
        leave = method(page, "DeactivateSurfaces")
        check_subscriptions(enter, leave, [("VM.SurfaceRefreshRequested", "OnSurfaceRefreshRequested")])
        cs.require_in_order(enter, "var pageGeneration = Interlocked.Increment(ref _pageGeneration);", "_pageAlive = true;",
                            "_refreshTimer.Tick += (_, _) =>", "if (_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration))",
                            "LayoutSurfaces();", where="multi-view timer")
        cs.require_in_order(leave, "_pageAlive = false;", "Interlocked.Increment(ref _pageGeneration);", "_refreshTimer?.Stop();",
                            "VM.SurfaceRefreshRequested -= OnSurfaceRefreshRequested;", "cell.Detach();", where="multi-view detach")
        refresh = method(page, "OnSurfaceRefreshRequested")
        self.assertIn("var pageGeneration = Volatile.Read(ref _pageGeneration); DispatcherQueue.TryEnqueue(() =>", refresh)
        queued = block(refresh, "DispatcherQueue.TryEnqueue(() =>")
        valid = block(queued, "if (_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration) && !_savingLayout)")
        self.assertIn("LayoutSurfaces();", valid)
        for name in ("RdpChannelPage.xaml.cs", "RdpMultiViewPage.xaml.cs"):
            self.assertNotIn("VM.EmbedClientChanged", code(cs.read_text(cs.VIEWS / name)))

    def test_commented_unsubscribe_cannot_be_satisfied_by_load_time_removal(self):
        ctor = cs.method_body(cs.read_text(cs.VIEWS / "TaskWorkspacePage.xaml.cs"), "TaskWorkspacePage")
        remove = "VM.SessionsChanged -= OnSessionsChanged;"
        before, marker, after = ctor.partition("Unloaded +=")
        self.assertIn(remove, after)
        broken = code(before + marker + after.replace(remove, f"/* {remove} */", 1))
        with self.assertRaisesRegex(AssertionError, "missing unsubscribe: VM.SessionsChanged"):
            check_subscriptions(block(broken, "Loaded += (_, _) =>"), block(broken, "Unloaded += (_, _) =>"),
                                [("VM.SessionsChanged", "OnSessionsChanged")])

    def test_settings_reload_reads_snapshots_and_has_no_mcp_service_access(self):
        sync = method("SettingsPage.xaml", "SyncSettingsSnapshot")
        self.assertIn("VM.CaptureSettingsUiSnapshot()", sync)
        self.assertIn("SyncMcpControlsUnsafe();", sync)
        self.assertIn("RefreshScriptAdaptationStatus();", sync)
        self.assertIn("RefreshExternalLogSection();", sync)

        mcp_sync = method("SettingsPage.xaml", "SyncMcpControlsUnsafe")
        self.assertIn("var snapshot = VM.CaptureMcpUiSnapshot();", mcp_sync)
        for field in ("snapshot.Enabled", "snapshot.Locked", "snapshot.WindowVideoEnabled"):
            self.assertIn(field, mcp_sync)
        self.assertIn("SyncNumberFields();", mcp_sync)
        special = method("SettingsPage.xaml", "SyncSpecialSettings")
        self.assertIn("VM.CaptureSpecialSetting(key)", special)
        self.assertIn("SpecialSettingKey.UuSessionFix", special)

        copy = method("SettingsPage.xaml", "OnCopyMcpEndpoint")
        self.assertIn("VM.CaptureMcpUiSnapshot().Endpoint", copy)

        page = code(cs.read_text(cs.VIEWS / "SettingsPage.xaml.cs"))
        for forbidden in ("App.McpServer", "UuSessionFixService.", "VM.Config.McpEnabled =",
                          "VM.Config.McpPort =", "VM.Config.McpWindowVideoEnabled =",
                          "VM.Config.McpWindowVideoFps =", "VM.RdpSettings.UuSessionFixEnabled ="):
            self.assertNotIn(forbidden, page, f"page still writes directly: {forbidden}")

        onboarding = method("SettingsPage.xaml", "OnRestartOnboarding")
        self.assertIn("dialog.Start(replay: true);", onboarding)
        start = method("InitWizardDialog.xaml", "Start")
        self.assertIn("_replay = replay;", start)
        self.assertIn("_controller = new InitWizardController(App.Wizard);", start)

    def test_settings_and_task_pages_use_vm_boundaries_without_mutable_config_access(self):
        paths = sorted(cs.VIEWS.glob("SettingsPage*.cs")) + sorted(cs.VIEWS.glob("TasksPage*.cs"))
        self.assertGreater(len(paths), 4)
        for path in paths:
            with self.subTest(file=path.name):
                page = code(cs.read_text(path))
                self.assertNotRegex(page, r"\bVM\.Config(?!Saved)\b",
                                    f"{path.name} reads or writes mutable config directly")
                self.assertNotRegex(page, r"\bVM\.RdpSettings\b",
                                    f"{path.name} reads or writes mutable RDP config directly")
                self.assertNotIn("App.McpServer", page)
                self.assertNotIn("UuSessionFixService.", page)

        numeric = method("SettingsPage.NumericInput", "InitializeNumberFields")
        enter = block(numeric, "Loaded += (_, _) =>")
        leave = block(numeric, "Unloaded += (_, _) =>")
        check_subscriptions(enter, leave, [("VM.SettingsNumericValuesChanged", "OnNumberChanged")])

        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        settings_snapshot = source_method(vm_path, "CaptureSettingsUiSnapshot")
        mcp_snapshot = source_method(vm_path, "CaptureMcpUiSnapshot")
        self.assertIn("EnsureSettingsNumericWatch();", settings_snapshot)
        self.assertIn("EnsureSettingsNumericWatch();", mcp_snapshot)

    def test_task_script_preference_goes_through_vm_and_restores_on_save_failure(self):
        click = method("TaskEditorControl.ScriptCatalog", "OnScriptMirrorChyanClick")
        cs.require_in_order(click, "var generation = _loadGeneration;", "if (!IsCurrentPage(generation)) return;",
                            "var previous = VM.ScriptPreferMirrorChyan;",
                            "await VM.SetScriptPreferMirrorChyanAsync(enabled, correlation);", "catch (Exception error)",
                            "if (!IsCurrentPage(generation)) return;",
                            "ScriptMirrorChyanCheckBox.IsChecked = previous;",
                            "finally", "if (IsCurrentPage(generation)) RefreshScriptSummary(EditorTask);", where="script mirror preference")
        scripts = cs.collapse_ws(cs.mask_csharp(cs.read_text(cs.APP / "ViewModels/HostPageModels.Tasks.Scripts.cs"), keep_strings=True))
        cs.require_in_order(scripts, "ITaskPage.SetScriptPreferMirrorChyanAsync(", 'await TaskWriteAsync(basis, new("profile",',
                            'basis.Revision, "script-mirror", Enabled: enabled, Version: basis.Version)',
                            "if (Current?.Profile?.ScriptMirror != enabled) throw", where="script mirror receipt")
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        save = source_method(vm_path, "TrySetScriptPreferMirrorChyan")
        cs.require_in_order(save, "TrySaveEdit(\"settings.script-mirror-chyan\"",
                            "Config.PreferMirrorChyanForScripts = enabled",
                            "Config.PreferMirrorChyanForScripts = previous", where="script mirror save")

    def test_tasks_choose_directory_guards_every_awaited_continuation(self):
        body = source_method(cs.VIEWS / "TaskEditorControl.ScriptCatalog.cs", "OnChooseScriptDirectory")
        self.assertEqual([], choose_directory_guard_issues(body))
        self.assertGreaterEqual(body.count(TASK_PAGE_GUARD), 14)
        self.assertNotIn("_isPageLoaded", body)
        self.assertNotIn("CanSetScriptPath(task, channelId)", body)

        first_write = body.index("SetCatalogScriptPath(task, library, project, path, useEntryDefaults);")
        self.assertTrue(body[:first_write].rstrip().endswith(TASK_PAGE_GUARD))
        self.assertIn("ReferenceEquals(_scriptFolderTask, task)", body)
        self.assertIn("CanSetScriptPath(task, channelId, generation) && task.ScriptPath == originalPath", body)

    def test_tasks_choose_directory_rejects_stale_write_and_error_variants(self):
        body = source_method(cs.VIEWS / "TaskEditorControl.ScriptCatalog.cs", "OnChooseScriptDirectory")
        self.assertEqual([], choose_directory_guard_issues(body))

        stale_task_write = without_immediate_guard(
            body, "SetCatalogScriptPath(task, library, project, path, useEntryDefaults);")
        issues = choose_directory_guard_issues(stale_task_write)
        self.assertTrue(any("shared TaskConfig write lacks" in issue for issue in issues), issues)

        stale_remote_error = without_immediate_guard(
            body, 'await DialogHelper.ShowMessageAsync("路径格式不正确"')
        issues = choose_directory_guard_issues(stale_remote_error)
        self.assertTrue(any("remote path error dialog lacks" in issue for issue in issues), issues)

        stale_selector_cleanup = body.replace(
            "var stillCurrent = IsCurrentPage(generation);", "var stillCurrent = true;", 1)
        issues = choose_directory_guard_issues(stale_selector_cleanup)
        self.assertTrue(any("finally continuation lacks" in issue for issue in issues), issues)

    def test_settings_uu_failure_rolls_back_even_after_unload(self):
        vm_path = cs.APP / "ViewModels" / "MainViewModel.SpecialSettings.cs"
        load = source_method(vm_path, "ApplySpecialUuAsync")
        self.assertIn("await ApplyUuSessionFixHookAsync(command.RequestId)", load)
        self.assertNotIn("IsCurrentLoad", load)
        self.assertIn("if (!IsCurrentSpecialCommand(command, revision))", load)
        cs.require_in_order(load, "await RunOnUiThreadAsync(() =>",
                             "if (!IsCurrentSpecialCommand(command, revision)) return;",
                             "rolledBack = TryRestoreUuSessionFix(expected: true, target: previous, command.RequestId);",
                             where="UU exact command rollback")
        self.assertIn("UuFixOutcome.ServiceNotRunning", load)
        handler = method("SettingsPage.xaml", "OnUuFixToggled")
        self.assertIn("SubmitSpecialSettingAsync(sender, SpecialSettingKey.UuSessionFix)", handler)
        render = method("SettingsPage.xaml", "OnSpecialSettingsChanged")
        cs.require_in_order(render, "if (!IsCurrentLoad(generation)) return;", "SyncSpecialSettings();",
                             where="UU projection generation")
        sync = method("SettingsPage.xaml", "SyncSpecialSettings")
        self.assertIn("UuFixStatusText.Text = snapshot.Status;", sync)
        self.assertIn("toggle.IsOn = snapshot.Value;", sync)

    def test_mcp_toggles_use_vm_results_and_restore_controls(self):
        enabled = method("SettingsPage.xaml", "OnMcpEnabledToggled")
        current = "if (!IsCurrentLoad(generation)) return;"
        cs.require_in_order(enabled, "VM.CaptureMcpUiSnapshot()", "var generation = _loadGeneration;",
                            "await VM.TryApplyMcpEnabledAsync(toggle.IsOn, correlation)", current,
                            "if (!result.Saved)", "RestoreSettingToggle(toggle, result.Snapshot.Enabled, correlation);",
                            "else if (!result.Applied)", "RestoreSettingToggle(toggle, result.Snapshot.Enabled, correlation);",
                            "result.RolledBack", "SyncMcpControls();",
                            where="MCP toggle")
        port = method("SettingsPage.xaml", "SaveMcpPort")
        cs.require_in_order(port, "var generation = _loadGeneration;", "await VM.TryApplyMcpPortAsync(port, correlation)",
                            current, "if (!result.Saved)",
                            "else if (!result.Applied)", "result.RolledBack", "SyncMcpControls();", where="MCP port")
        video = method("SettingsPage.xaml", "OnWindowVideoToggled")
        restore = "RestoreSettingToggle(toggle, result.Snapshot.WindowVideoEnabled, correlation);"
        cs.require_in_order(video, "var generation = _loadGeneration;", "await VM.TryApplyMcpWindowVideoAsync(toggle.IsOn, correlation)",
                            current, "if (!result.Saved)", restore, "else if (!result.Applied)", restore,
                            "SyncMcpControls();", where="window video")
        fps = method("SettingsPage.xaml", "SaveWindowVideoFps")
        cs.require_in_order(fps, "var generation = _loadGeneration;", "await VM.TryApplyMcpWindowVideoFpsAsync(fps, correlation)",
                            "if (IsCurrentLoad(generation))", where="window video FPS")
        self.assertIn("SyncMcpControls();", block(fps, "if (IsCurrentLoad(generation))"))

    def test_host_mcp_ui_reflects_confirmed_policy_and_listening_port(self):
        source = cs.read_text(cs.APP / "ViewModels/HostPageModels.Settings.Network.cs")
        model = cs.collapse_ws(cs.mask_csharp(source, keep_strings=True))
        cs.require_in_order(model, "IMcpSettings.CaptureMcpUiSnapshot()", 'Current?.Profile?.Policy?.Mcp is "read" or "write"',
                            "active ? s?.ListeningMcpPort ?? 0 : s?.McpPort", "SettingsOnline && active && port is >= 1024 and <= 65535",
                            "IMcpSettings.TryApplyMcpEnabledAsync(", "await Views.SettingsPage.RequestHostPermissionsAsync(true)",
                            "await Views.SettingsPage.ConfirmHostSettingsAsync(", 'new("revoke-mcp", Target: "all", Enabled: false)',
                            'Current?.Profile?.Policy?.Mcp == "off"', "IMcpSettings.TryApplyMcpPortAsync(",
                            'Current?.Profile?.Policy?.Mcp == "off" && await SavePreferenceAsync("mcp-port", port.ToString())',
                            'Current?.Profile?.Preferences?.McpPort == port && Current?.Profile?.Policy?.Mcp == "off"',
                            where="Host MCP settings")
        self.assertNotIn("App.McpServer", model)

    def test_mcp_vm_contract_separates_saved_applied_and_rolled_back(self):
        vm = code(cs.read_text(cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"))
        self.assertIn("internal readonly record struct McpApplyResult(", vm)
        for member in ("bool Changed,", "bool Saved,", "bool Applied,", "bool RolledBack,",
                       "McpUiSnapshot Snapshot,", "string Error)"):
            self.assertIn(member, vm)
        vm_path = cs.APP / "ViewModels" / "MainViewModel.McpConfiguration.cs"
        snapshot = source_method(vm_path, "CaptureMcpUiSnapshot")
        self.assertIn("_mcpServer = mcpServer;", code(cs.read_text(cs.APP / "ViewModels/MainViewModel.cs")))
        cs.require_in_order(snapshot, "var server = _mcpServer;", "server?.IsEnabled ?? Config.McpEnabled",
                            "server?.IsEnvOverridden == true", "Config.McpWindowVideoEnabled",
                            "RdpSettings.UuSessionFixEnabled", "server?.Endpoint ??", where="MCP snapshot")
        enabled = source_method(vm_path, "TryApplyMcpEnabled")
        cs.require_in_order(enabled, "if (previous == enabled)", "TryApplyMcpRuntime(Config.McpEnabled",
                            "TrySaveEdit(\"settings.mcp-enabled\"", "TryApplyMcpRuntime(Config.McpEnabled",
                            "TrySaveEdit(\"settings.mcp-enabled-rollback\"", "var restored = rolledBack && TryApplyMcpRuntime",
                            "return new(true, true, false, restored",
                            where="MCP enabled apply/rollback")
        port = source_method(vm_path, "TryApplyMcpPort")
        cs.require_in_order(port, "if (previous == port)", "TryApplyMcpRuntime(Config.McpEnabled",
                            "TrySaveEdit(\"settings.mcp-port\"", "TryApplyMcpRuntime(Config.McpEnabled",
                            "TrySaveEdit(\"settings.mcp-port-rollback\"", "var restored = rolledBack && TryApplyMcpRuntime",
                            "return new(true, true, false, restored",
                            where="MCP port apply/rollback")
        restore = source_method(vm_path, "RestoreUuSessionFixAsync")
        cs.require_in_order(restore, "RunOnUiThreadSync(", "TryRestoreUuSessionFix(", "settings.uu-session-fix-rollback",
                            where="UU rollback UI boundary")
        server = code(cs.read_text(cs.APP / "Services" / "YomoriMcpServer.cs"))
        self.assertIn("public bool TryApplyConfig(bool configEnabled, int configPort, out string error)", server)
        self.assertIn("public void ApplyConfig(bool configEnabled, int configPort) => _ = TryApplyConfig(", server)
        catch = block(source_method(cs.APP / "Services" / "YomoriMcpServer.cs", "TryApplyConfig"), "catch (Exception ex)")
        self.assertIn("_enabled = false;", catch)
        self.assertIn("return false;", catch)

    def test_mcp_listener_failure_closes_but_allows_reapply(self):
        path = cs.APP / "Services" / "YomoriMcpServer.cs"
        apply = source_method(path, "TryApplyConfig")
        cs.require_in_order(
            apply,
            "try {",
            "var listener = StartLoopbackListener(_port);",
            "_listener = listener;",
            "var cts = new CancellationTokenSource();",
            "_listenerCts = cts;",
            "catch (Exception ex)",
            "_enabled = false;",
            "StopListenerUnsafe();",
            "FailureLog.Write(",
            "return false;",
            where="MCP listener failure")
        catch = block(apply, "catch (Exception ex)")
        cs.require_in_order(catch, "_enabled = false;", "StopListenerUnsafe();", "return false;",
                            where="MCP listener cleanup")
        self.assertNotIn("return true;", catch)
        self.assertNotIn("_disposed = 1", apply)
        self.assertIn("if (wasListening && !portChanged) return true;", apply)

        stop = source_method(path, "StopListenerUnsafe")
        cs.require_in_order(
            stop,
            "_listenerCts?.Cancel();",
            "_frameTimer?.Dispose(); _frameTimer = null;",
            "ReapFrames(all: true);",
            "_listener?.Stop(); _listener?.Close();",
            "_listenerCts?.Dispose();",
            "(_listenerCts, _listener) = (null, null);",
            where="idempotent listener stop")

    def test_settings_async_callbacks_capture_and_check_load_generation(self):
        for name in ("SubmitSpecialSettingAsync", "OnHangDumpToggled", "OnExportDiagnostic",
                     "OnImportTaskLogModel", "RefreshExternalLogUsageAsync", "PruneExternalLogsAsync",
                     "OnCheckScriptAdaptation", "RefreshRdpSectionAsync",
                     "RunHostRdpSetupAsync", "OnRdpPickIni", "OnRdpUnlock",
                     "OnRdpRestoreRegistry", "OnRdpUninstall", "OnRdpBackups"):
            with self.subTest(method=name):
                body = method("SettingsPage.xaml", name)
                self.assertTrue("generation" in body and "IsCurrentLoad(generation)" in body,
                                f"missing generation guard in {name}")
        prefs = method("SettingsPage.xaml", "OnMcpDisplayPreferencesChanged")
        cs.require_in_order(prefs, "var generation = _loadGeneration;", "if (!DispatcherQueue.HasThreadAccess)",
                            "DispatcherQueue.TryEnqueue(() => ApplyMcpDisplayPreferences(generation))",
                            where="MCP preferences dispatch")
        apply_prefs = method("SettingsPage.xaml", "ApplyMcpDisplayPreferences")
        self.assertIn("if (!IsCurrentLoad(generation)) return;", apply_prefs)
        progress = method("SettingsPage.xaml", "OnReadinessPropertyChanged")
        cs.require_in_order(progress, "var generation = _loadGeneration;", "case nameof(ISettingsPage.SettingsState):",
                            "if (IsCurrentLoad(generation)) RenderHostUpdate();", where="Host update progress")
        update = method("SettingsPage.Host", "OnCheckUpdate")
        cs.require_in_order(update, "var generation = _loadGeneration;", "await VM.CheckUpdateAsync();", "finally",
                            "RunOnUi(queue, () =>", "if (!IsCurrentLoad(generation)) return;", "SetUpdateBusy(false);",
                            "RenderHostUpdate();", "if (!accepted) ShowSettingsStatus(", where="update result dispatch")
        host = code(cs.read_text(cs.VIEWS / "SettingsPage.Host.cs"))
        self.assertIn("OnSaveGitHubToken(object sender, RoutedEventArgs e) => await ChangeTokenAsync(true);", host)
        token = method("SettingsPage.Host", "ChangeTokenAsync")
        cs.require_in_order(token, "var generation = _loadGeneration;", "var sequence = ++_tokenActionSeq;",
                            "await VM.ChangeGitHubTokenAsync(", "RunOnUi(queue, () =>",
                            "if (!IsCurrentLoad(generation) || sequence != _tokenActionSeq) return;", "GitHubTokenState.Text = message;",
                            "finally", "RunOnUi(queue, () =>", "if (IsCurrentLoad(generation) && sequence == _tokenActionSeq)",
                            "GitHubTokenSaveButton.IsEnabled = GitHubTokenClearButton.IsEnabled = true;", where="token action dispatch")
        post = method("SettingsPage.xaml", "PostUi")
        cs.require_in_order(post, "if (_unloaded)", "var generation = _loadGeneration;",
                            "if (IsCurrentLoad(generation)) action();", where="PostUi generation")
        page_loaded = method("SettingsPage.xaml", "OnPageLoaded")
        cs.require_in_order(page_loaded, "var generation = _loadGeneration;",
                            "await RefreshRdpSectionAsync(announce: false, generation);", where="settings page load")

    def test_tasks_queued_callbacks_and_async_drafts_reject_stale_load(self):
        helper = code(cs.read_text(cs.VIEWS / "TaskEditorControl.xaml.cs"))
        self.assertIn("private bool IsCurrentPage(long generation) => generation == _loadGeneration && _isPageLoaded;", helper)
        ctor = method("TaskEditorControl.xaml", "TaskEditorControl")
        cs.require_in_order(ctor, "Loaded += (_, _) =>", "_loadGeneration++;", "_isPageLoaded = true;", "Unloaded += (_, _) =>", "_loadGeneration++;", "_isPageLoaded = false;", "_scriptTransfer?.Cancel();", where="editor lifecycle")
        for name in ("FocusSubtaskName", "ShowToggleNotice", "PlayDetailTransition", "OnBrowseSubtaskProfile", "OnBrowseSubtaskScript", "OnBrowseScript"):
            with self.subTest(method=name):
                body = method("TaskEditorControl.xaml", name)
                self.assertIn("var generation = _loadGeneration;", body)
                self.assertIn("generation", body)
        catalog = source_method(cs.VIEWS / "TaskEditorControl.ScriptCatalog.cs", "OnChooseScriptDirectory")
        self.assertIn("!IsCurrentPage(generation)", catalog)
        settings = code(cs.read_text(cs.VIEWS / "TaskEditorControl.ScriptSettings.cs"))
        self.assertIn("if (_changingSettings || _settingsTask is not { } task || !IsSettingsTarget(task)) return;", settings)
        self.assertIn("IsSettingsTarget(TaskConfig task) => IsEditorTarget(task)", settings)
if __name__ == "__main__":
    unittest.main()
