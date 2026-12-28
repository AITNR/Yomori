"""P8.2 offline launch guard. Inspect source and in-memory copies only.

This test never launches a process, calls a Windows API, loads .NET, or
compiles C#. Mutations below are applied only to Python strings in memory.
"""

from pathlib import Path
import re
import unittest
from unittest.mock import patch

if __package__:
    from .verify_tasks_script_settings import mask_csharp, matching_delimiter
else:
    from verify_tasks_script_settings import mask_csharp, matching_delimiter


WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App"
LAUNCH_SERVICE = APP / "Services/Scripting/ScriptLaunchService.cs"
RUNNER = APP / "Services/ScriptRunner.cs"

EXPECTED_STATUSES = [
    "Ready",
    "EmptyScriptPath",
    "ScriptNotFound",
    "InvalidScriptPath",
    "ScriptAccessFailed",
    "CommandBuildFailed",
    "OkApEnvironmentUnconfirmed",
]

_METHOD_DECL = re.compile(
    r"(?m)^[ \t]*(?:(?:public|private|internal|protected|static|sealed|partial|"
    r"async|unsafe|override|new)\s+)+[\w<>?,.\[\]]+\s+"
    r"(?P<name>[A-Za-z_]\w*)\s*\("
)


def read(path):
    return path.read_text(encoding="utf-8-sig")


def compact(text):
    return re.sub(r"\s+", "", text)


def _compact_index(text):
    chars = []
    positions = []
    for index, char in enumerate(text):
        if not char.isspace():
            chars.append(char)
            positions.append(index)
    return "".join(chars), positions


def compact_span(text, needle):
    """Locate a whitespace-insensitive expression while preserving source offsets."""
    compacted, positions = _compact_index(text)
    target = compact(needle)
    if compacted.count(target) != 1:
        raise AssertionError(
            f"Expected one occurrence of {needle!r}, found {compacted.count(target)}"
        )
    start = compacted.index(target)
    return positions[start], positions[start + len(target) - 1] + 1


def launch_calls(raw):
    """Offsets in the original C#; interpolation expressions count, literal/format text does not."""
    code = mask_csharp(raw, keep_interpolations=True)
    return list(re.finditer(r"\bProcessLauncher\s*\.\s*Start\s*\(", code))


def method_views(raw, name):
    masked = mask_csharp(raw)
    matches = [match for match in _METHOD_DECL.finditer(masked) if match["name"] == name]
    if len(matches) != 1:
        raise AssertionError(f"Expected one declaration of {name}, found {len(matches)}")
    match = matches[0]
    open_paren = masked.find("(", match.end() - 1)
    close_paren = matching_delimiter(masked, open_paren, "(", ")")
    if close_paren < 0:
        raise AssertionError(f"Unbalanced parameters for {name}")
    open_brace = masked.find("{", close_paren + 1)
    close_brace = matching_delimiter(masked, open_brace, "{", "}")
    if open_brace < 0 or close_brace < 0:
        raise AssertionError(f"Missing method body for {name}")
    return raw[open_brace + 1:close_brace], masked[open_brace + 1:close_brace]


def enum_views(raw, name):
    masked = mask_csharp(raw)
    match = re.search(rf"\benum\s+{re.escape(name)}\b", masked)
    if not match:
        raise AssertionError(f"Missing enum {name}")
    open_brace = masked.find("{", match.end())
    close_brace = matching_delimiter(masked, open_brace, "{", "}")
    if open_brace < 0 or close_brace < 0:
        raise AssertionError(f"Unbalanced enum {name}")
    return raw[open_brace + 1:close_brace], masked[open_brace + 1:close_brace]


def block_after(raw, masked, position):
    # A later sibling block must not be mistaken for this branch's body.
    open_brace = position
    while open_brace < len(masked) and masked[open_brace].isspace():
        open_brace += 1
    if open_brace >= len(masked) or masked[open_brace] != "{":
        raise AssertionError("Expected a directly attached block")
    close_brace = matching_delimiter(masked, open_brace, "{", "}")
    if open_brace < 0 or close_brace < 0:
        raise AssertionError("Missing or unbalanced block")
    return raw[open_brace + 1:close_brace], masked[open_brace + 1:close_brace], close_brace + 1


def if_block_views(raw, masked, condition):
    start, _ = compact_span(masked, f"if ({condition})")
    open_paren = masked.find("(", start)
    close_paren = matching_delimiter(masked, open_paren, "(", ")")
    if close_paren < 0:
        raise AssertionError(f"Unbalanced if condition {condition!r}")
    return block_after(raw, masked, close_paren + 1)


def switch_block_views(raw, masked, expression):
    start, _ = compact_span(masked, f"switch ({expression})")
    open_paren = masked.find("(", start)
    close_paren = matching_delimiter(masked, open_paren, "(", ")")
    if close_paren < 0:
        raise AssertionError(f"Unbalanced switch {expression!r}")
    return block_after(raw, masked, close_paren + 1)


def case_block_views(raw, masked, labels):
    _, end = compact_span(masked, labels)
    return block_after(raw, masked, end)


def catch_block_views(raw, masked, header):
    _, end = compact_span(masked, header)
    return block_after(raw, masked, end)


class ScriptLaunchGuard(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.service_raw = read(LAUNCH_SERVICE)
        cls.runner_raw = read(RUNNER)

    def assert_ordered(self, code, *steps):
        cursor = 0
        for step in steps:
            token = compact(step)
            position = code.find(token, cursor)
            if position < 0:
                raise AssertionError(f"Missing or out of order: {step}")
            cursor = position + len(token)

    def assert_mutation_rejected(self, attribute, label, replacements, test_name):
        original = getattr(type(self), attribute)
        changed = original
        for old, new in replacements:
            if changed.count(old) != 1:
                raise AssertionError(
                    f"{label}: expected one mutation source {old!r}, found {changed.count(old)}"
                )
            changed = changed.replace(old, new, 1)
        self.assertNotEqual(original, changed, label)
        with patch.object(type(self), attribute, changed):
            with self.assertRaises(AssertionError, msg=label):
                getattr(self, test_name)()

    def test_prepare_order_and_all_statuses(self):
        enum_raw, _ = enum_views(self.service_raw, "PreparationStatus")
        members = re.findall(r"\b[A-Z][A-Za-z0-9_]*\b", mask_csharp(enum_raw))
        self.assertEqual(members, EXPECTED_STATUSES)

        prepare_raw, prepare_masked = method_views(self.service_raw, "Prepare")
        code = compact(prepare_masked)
        self.assert_ordered(
            code,
            "(request.ScriptPath ?? string.Empty).Trim()",
            "if (scriptText.Length == 0) return Failure(PreparationStatus.EmptyScriptPath);",
            "scriptPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(scriptText));",
            "if ((readAttributes(scriptPath) & FileAttributes.Directory) != 0)",
            "FileNotFoundException or DirectoryNotFoundException => PreparationStatus.ScriptNotFound",
            "ArgumentException or NotSupportedException or PathTooLongException => "
            "PreparationStatus.InvalidScriptPath",
            "_ => PreparationStatus.ScriptAccessFailed",
            "return Failure(status, ex, scriptPath);",
            "var sourceRoot = request.ScriptProjectId == OneDragonInstallation.ProjectId",
            "? OneDragonInstallation.GetSourceRoot(scriptPath) : null;",
            "command = buildCommand(new CommandInput(scriptPath, sourceRoot, "
            "request.UseArgs, request.Args));",
            "return Failure(PreparationStatus.CommandBuildFailed, ex, scriptPath);",
            "var workingDirectory = sourceRoot ?? Path.GetDirectoryName(scriptPath) ?? "
            "request.FallbackWorkingDirectory;",
            "var workerPath = Path.Combine(workingDirectory,",
            "var launchOkAp = (request.MonitorKind == MonitorKinds.Direct || "
            "request.UsesOkWindowMonitor)",
            "if (launchOkAp)",
            "var workerFound = ProbeFile(workerPath, readAttributes, out var workerError);",
            "var entryPath = Path.Combine(workingDirectory,",
            "var entryFound = ProbeFile(entryPath, readAttributes, out var entryError);",
            "if (!workerFound || !entryFound)",
            "return Failure(PreparationStatus.OkApEnvironmentUnconfirmed,",
            "var plan = new LaunchPlan(",
            "return new Preparation(PreparationStatus.Ready, plan);",
        )

        service_masked = mask_csharp(self.service_raw, keep_interpolations=True)
        self.assertRegex(
            service_masked,
            r"private\s+static\s+Preparation\s+Failure\s*\([^)]*\)\s*=>\s*"
            r"new\s*\(\s*status\s*,\s*null\s*,\s*error\s*,\s*failedPath\s*\)\s*;",
        )
        probe_raw, probe_masked = method_views(self.service_raw, "ProbeFile")
        self.assertIn(
            compact("return (readAttributes(path) & FileAttributes.Directory) == 0;"),
            compact(probe_masked),
        )
        probe_code = compact(mask_csharp(probe_raw, keep_strings=True))
        self.assertIn(
            compact("""catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.script-launch-service.probe-file.2d213d05", handledRoute: true);
                error = ex;
                return false;
            }"""),
            probe_code,
        )
        self.assertEqual(probe_code.count("FailureLog.Write("), 1)

        # Only these three reviewed, default-off catch traces are permitted.
        # Locate exact lexical spans, prove that they occur as executable code
        # in the appropriate catch, then strip only those spans before the
        # existing deny-list (including FailureLog) is applied.
        allowed_traces = (
            "catch-route.forwarded.script-launch-service.prepare.59f963ba",
            "catch-route.forwarded.script-launch-service.prepare.6fb9d1be",
            "catch-route.delegated.script-launch-service.probe-file.2d213d05",
        )
        trace_view = mask_csharp(self.service_raw, keep_strings=True)
        without_traces = list(self.service_raw)
        guards = []
        for operation in allowed_traces:
            guard = (
                'if (FailureLog.HandledRouteTraceEnabled) '
                f'FailureLog.Write("{operation}", handledRoute: true);'
            )
            start, end = compact_span(trace_view, guard)
            masked_guard = compact(mask_csharp(guard, keep_interpolations=True))
            self.assertEqual(compact(service_masked[start:end]), masked_guard)
            guards.append(masked_guard)
            for pos in range(start, end):
                if without_traces[pos] not in "\r\n":
                    without_traces[pos] = " "
        self.assertIn(
            compact("catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {")
            + guards[0] + compact("var status = ex switch"),
            code,
        )
        self.assertIn(
            compact("catch (Exception ex) {") + guards[1]
            + compact("return Failure(PreparationStatus.CommandBuildFailed, ex, scriptPath); }"),
            code,
        )
        self.assertIn(
            compact("catch (Exception ex) {") + guards[2] + compact("error = ex; return false; }"),
            compact(probe_masked),
        )
        service_masked = mask_csharp("".join(without_traces), keep_interpolations=True)
        for forbidden in (
            "ProcessLauncher",
            "Process.Start",
            "File.GetAttributes",
            "File.Exists",
            "Directory.Exists",
            "SnapshotProcesses",
            "Guid.NewGuid",
            "FailureLog",
            "TaskProcessScope",
            "CleanupForStop",
            "BuildCleanupPlan",
            "_learnedImageNames",
            "_scriptDescendants",
        ):
            self.assertNotIn(forbidden, service_masked, forbidden)
        self.assertIn("readAttributes", prepare_raw)
        self.assertIn("buildCommand", prepare_raw)

    def test_failure_or_ready_without_plan_never_reaches_process_launcher(self):
        core_raw, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        guard_raw, guard_masked, guard_end = if_block_views(
            core_raw,
            core_masked,
            "!preparation.Ready || preparation.Plan is not { } plan",
        )
        calls = launch_calls(core_raw)
        self.assertEqual(len(calls), 1, "RunOneTaskCore must contain exactly one launch")
        self.assertGreaterEqual(calls[0].start(), guard_end)

        self.assertTrue(compact(guard_masked).startswith("switch(preparation.Status){"),
                        "Every failed preparation must enter the status switch unconditionally")
        switch_raw, switch_masked, _ = switch_block_views(
            guard_raw, guard_masked, "preparation.Status"
        )
        status_refs = re.findall(
            r"case\s+ScriptLaunchService\s*\.\s*PreparationStatus\s*\.\s*(\w+)",
            switch_masked,
        )
        switch_order = [
            "EmptyScriptPath",
            "ScriptNotFound",
            "InvalidScriptPath",
            "ScriptAccessFailed",
            "CommandBuildFailed",
            "Ready",
            "OkApEnvironmentUnconfirmed",
        ]
        self.assertEqual(status_refs, switch_order)
        self.assertEqual(set(status_refs), set(EXPECTED_STATUSES))

        case_blocks = [
            (
                "case ScriptLaunchService.PreparationStatus.EmptyScriptPath:",
                "EmptyScriptPath",
            ),
            (
                "case ScriptLaunchService.PreparationStatus.ScriptNotFound:"
                "case ScriptLaunchService.PreparationStatus.InvalidScriptPath:"
                "case ScriptLaunchService.PreparationStatus.ScriptAccessFailed:",
                "file errors",
            ),
            (
                "case ScriptLaunchService.PreparationStatus.CommandBuildFailed:"
                "case ScriptLaunchService.PreparationStatus.Ready:"
                "default:",
                "build errors and Ready without Plan",
            ),
            (
                "case ScriptLaunchService.PreparationStatus.OkApEnvironmentUnconfirmed:",
                "OkApEnvironmentUnconfirmed",
            ),
        ]
        for labels, name in case_blocks:
            with self.subTest(branch=name):
                _, branch_masked, _ = case_block_views(switch_raw, switch_masked, labels)
                branch_code = compact(branch_masked)
                self.assertTrue(
                    branch_code.endswith("returnRunOutcome.Continue;"),
                    f"{name} must return Continue",
                )
                self.assertNotIn("ProcessLauncher.Start(", branch_code)

    def test_error_copy_and_shared_window_diagnostics(self):
        core_raw, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        guard_raw, guard_masked, _ = if_block_views(
            core_raw,
            core_masked,
            "!preparation.Ready || preparation.Plan is not { } plan",
        )
        switch_raw, switch_masked, _ = switch_block_views(
            guard_raw, guard_masked, "preparation.Status"
        )

        empty_raw, _, _ = case_block_views(
            switch_raw,
            switch_masked,
            "case ScriptLaunchService.PreparationStatus.EmptyScriptPath:",
        )
        file_raw, _, _ = case_block_views(
            switch_raw,
            switch_masked,
            "case ScriptLaunchService.PreparationStatus.ScriptNotFound:"
            "case ScriptLaunchService.PreparationStatus.InvalidScriptPath:"
            "case ScriptLaunchService.PreparationStatus.ScriptAccessFailed:",
        )
        build_raw, _, _ = case_block_views(
            switch_raw,
            switch_masked,
            "case ScriptLaunchService.PreparationStatus.CommandBuildFailed:"
            "case ScriptLaunchService.PreparationStatus.Ready:"
            "default:",
        )
        okap_raw, _, _ = case_block_views(
            switch_raw,
            switch_masked,
            "case ScriptLaunchService.PreparationStatus.OkApEnvironmentUnconfirmed:",
        )

        self.assertIn('var message = $"任务「{name}」脚本路径为空，已跳过。";', empty_raw)
        self.assertIn('"脚本路径为空，已跳过"', empty_raw)

        for cause in ('"脚本不存在"', '"脚本路径非法"', '"无法访问脚本"'):
            self.assertIn(cause, file_raw)
        self.assertIn('var message = $"任务「{name}」{cause}，已跳过：{scriptText}";', file_raw)
        self.assertIn('$"{cause}，已跳过"', file_raw)

        self.assertIn('new InvalidOperationException("未生成启动计划")', build_raw)
        self.assertIn(
            'var message = $"任务「{name}」构建启动命令失败，已跳过：{error.Message}";',
            build_raw,
        )
        self.assertIn('"构建启动命令失败，已跳过"', build_raw)

        okap_message = (
            'var message = $"任务「{name}」无法确认 ok-ap 便携版的运行环境，'
            '请完整解压并重新绑定 ok-ap.cmd。诊断编号 {windowDiagnostics.Id}。";'
        )
        self.assertIn(okap_message, okap_raw)
        self.assertIn('"script-launch.ok-worker-file"', okap_raw)
        self.assertIn('"script-launch.ok-entry-file"', okap_raw)
        self.assertIn('"pythonw.exe"', okap_raw)
        self.assertIn('"main.py"', okap_raw)
        self.assertIn(
            'FailureLog.Write(operation + "-directory", correlation: windowDiagnostics.Id);',
            okap_raw,
        )
        self.assertIn(
            "FailureLog.Write(operation, probe.Error, windowDiagnostics.Id);",
            okap_raw,
        )

        core_code = compact(core_masked)
        self.assertEqual(core_masked.count("new MonitorDiagnostics()"), 1)
        self.assert_ordered(
            core_code,
            "using var windowDiagnostics = new MonitorDiagnostics();",
            "var preparation = ScriptLaunchService.Prepare(",
        )
        self.assertNotIn("new MonitorDiagnostics", okap_raw)

        session_condition = (
            "(launchOkAp || monitorOkWindow) && "
            "!NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out workerSession)"
        )
        session_raw, _, _ = if_block_views(core_raw, core_masked, session_condition)
        session_message = (
            'var message = $"任务「{name}」无法确认 OK 脚本的执行会话，已跳过。'
            '诊断编号 {windowDiagnostics.Id}。";'
        )
        self.assertIn(
            'FailureLog.Write("script-launch.ok-session", error, windowDiagnostics.Id);',
            session_raw,
        )
        self.assertIn(session_message, session_raw)
        self.assertNotIn("new MonitorDiagnostics", session_raw)
        self.assertIn("windowDiagnostics.Id", okap_raw)
        self.assertIn("windowDiagnostics.Id", session_raw)
        scrubbed_core = mask_csharp(core_raw, keep_strings=True)
        self.assertEqual(
            set(re.findall(r"诊断编号\s*\{([^}]+)\}", scrubbed_core)),
            {"windowDiagnostics.Id"},
        )
        self.assertIn(
            'FailureLog.Write("script-launch.ok-worker-timeout", '
            "correlation: windowDiagnostics.Id,",
            core_raw,
        )

    def test_plan_fields_and_fallback_working_directory_are_fully_mapped(self):
        service_strings = compact(mask_csharp(self.service_raw, keep_strings=True))
        self.assertRegex(
            mask_csharp(self.service_raw),
            r"internal\s+sealed\s+record\s+LaunchPlan\s*\(\s*"
            r"string\s+ScriptPath\s*,\s*string\?\s+OneDragonSourceRoot\s*,\s*"
            r"string\s+FileName\s*,\s*string\s+Arguments\s*,\s*"
            r"string\s+WorkingDirectory\s*,\s*string\s+OkApWorkerPath\s*,\s*"
            r"bool\s+LaunchOkAp\s*,\s*bool\s+TrackOkAp\s*\)\s*;",
        )
        self.assertRegex(
            mask_csharp(self.service_raw),
            r"internal\s+sealed\s+record\s+Request\s*\([^;]*"
            r"string\s+FallbackWorkingDirectory\s*\)\s*;",
        )
        self.assertIn(
            compact(
                "var plan = new LaunchPlan(scriptPath, sourceRoot, command.FileName, "
                "command.Arguments, workingDirectory, workerPath, launchOkAp, "
                "launchOkAp && !request.UsesOkWindowMonitor);"
            ),
            service_strings,
        )
        self.assertIn(
            compact(
                "var workingDirectory = sourceRoot ?? Path.GetDirectoryName(scriptPath) ?? "
                "request.FallbackWorkingDirectory;"
            ),
            service_strings,
        )
        self.assertIn(
            compact(
                r'var workerPath = Path.Combine(workingDirectory, '
                r'@"data\apps\ok-ap\python\pythonw.exe");'
            ),
            service_strings,
        )
        self.assertIn(
            compact(
                r'var entryPath = Path.Combine(workingDirectory, '
                r'@"data\apps\ok-ap\working\main.py");'
            ),
            service_strings,
        )

        core_raw, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        core_code = compact(core_masked)
        self.assertIn(
            compact(
                "new ScriptLaunchService.Request(task.ScriptPath, task.ScriptProjectId, "
                "task.UseArgs, task.Args, monitorSpec.Kind, task.UsesOkWindowMonitor, "
                "task.WaitMode, AppPaths.BaseDir)"
            ),
            core_code,
        )
        mapping = re.findall(
            r"var([A-Za-z_]\w*)=plan\.([A-Za-z_]\w*);", core_code
        )
        self.assertEqual(
            mapping,
            [
                ("scriptPath", "ScriptPath"),
                ("sourceRoot", "OneDragonSourceRoot"),
                ("fileName", "FileName"),
                ("arguments", "Arguments"),
                ("workingDirectory", "WorkingDirectory"),
                ("workerPath", "OkApWorkerPath"),
                ("launchOkAp", "LaunchOkAp"),
                ("trackOkAp", "TrackOkAp"),
            ],
        )

        runner_strings = compact(mask_csharp(self.runner_raw, keep_strings=True))
        self.assertIn(
            compact(
                "process = ProcessLauncher.Start(fileName, arguments, workingDirectory, "
                "requireElevation: launchOkAp);"
            ),
            runner_strings,
        )
        self.assertIn(
            compact("ProcessNamesForTask(task, scriptPath)"),
            runner_strings,
        )
        self.assertIn(
            compact(
                "ProcessLauncher.FindStartedChild(process.Pid, workerPath, launchedAt, "
                "workerSession, windowDiagnostics.Id, windowDiagnostics.Report)"
            ),
            runner_strings,
        )
        self.assertIn(
            compact(
                "var detail = sourceRoot is not null && ex is "
                "System.ComponentModel.Win32Exception { NativeErrorCode: 2 }"
            ),
            runner_strings,
        )

    def test_plain_onedragon_and_okap_launch_flags(self):
        service_strings = compact(mask_csharp(self.service_raw, keep_strings=True))
        runner_strings = compact(mask_csharp(self.runner_raw, keep_strings=True))

        self.assertIn(
            compact(
                "var sourceRoot = request.ScriptProjectId == OneDragonInstallation.ProjectId "
                "? OneDragonInstallation.GetSourceRoot(scriptPath) : null;"
            ),
            service_strings,
        )
        self.assertIn(
            compact(
                "var sourceRoot = input.OneDragonSourceRoot; "
                "var (commandFile, commandArguments) = sourceRoot is null "
                "? CommandLine.BuildTaskCommand(input.ScriptPath, input.UseArgs, "
                "input.Args ?? string.Empty) "
                ": CommandLine.BuildOneDragonSourceCommand(sourceRoot, input.UseArgs, "
                "input.Args ?? string.Empty);"
            ),
            runner_strings,
        )

        launch_flags = compact(
            r'''var launchOkAp = (request.MonitorKind == MonitorKinds.Direct || request.UsesOkWindowMonitor)
            && request.WaitMode != WaitModes.FireAndContinue
            && string.Equals(Path.GetFileName(scriptPath), "ok-ap.cmd", StringComparison.OrdinalIgnoreCase)
            && (!request.UseArgs || !CommandLine.LooksLikeFullCommand(request.Args))
            && (string.Equals(request.ScriptProjectId, "okap", StringComparison.OrdinalIgnoreCase)
                || ProbeFile(workerPath, readAttributes, out _));'''
        )
        self.assertIn(launch_flags, service_strings)
        self.assertIn(
            compact("launchOkAp && !request.UsesOkWindowMonitor"),
            service_strings,
        )
        self.assertIn(
            compact(
                r'''var workerFound = ProbeFile(workerPath, readAttributes, out var workerError);
                var entryPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\working\main.py");
                var entryFound = ProbeFile(entryPath, readAttributes, out var entryError);
                if (!workerFound || !entryFound)
                {
                    return Failure(PreparationStatus.OkApEnvironmentUnconfirmed,
                        !workerFound ? workerError : entryError,
                        !workerFound ? workerPath : entryPath);
                }'''
            ),
            service_strings,
        )

        self.assertIn(
            compact(
                "process = ProcessLauncher.Start(fileName, arguments, workingDirectory, "
                "requireElevation: launchOkAp);"
            ),
            runner_strings,
        )
        self.assertIn(compact("if (trackOkAp)"), runner_strings)
        self.assertIn(
            compact(
                "ProcessLauncher.FindStartedChild(process.Pid, workerPath, launchedAt, "
                "workerSession, windowDiagnostics.Id, windowDiagnostics.Report)"
            ),
            runner_strings,
        )
        core_raw, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        core_plain = compact(core_masked)
        self.assert_ordered(
            core_plain,
            "if (trackOkAp)",
            "ScriptLaunchConfirmation.WaitForOkWorker(",
            "() => stopwatch.Elapsed.TotalSeconds",
            "() => _stopRequested || step.Cleanup.Failure is not null",
            "() => ProcessLauncher.FindStartedChild(",
            "windowDiagnostics.EndObservation",
            "milliseconds => WaitPoll(milliseconds)",
            "if (worker is not null)",
            "TrackProcess(worker);",
            "UntrackProcess(process);",
            "process = worker;",
            "scope.Follow(worker.Pid);",
        )
        self.assertEqual(len(launch_calls(core_raw)), 1)

    def test_scope_and_pid_baseline_precede_core_and_handoff_is_ordered(self):
        wrapper_raw, _ = method_views(self.runner_raw, "RunOneTask")
        wrapper_code = compact(mask_csharp(wrapper_raw, keep_strings=True))
        self.assert_ordered(
            wrapper_code,
            'var cleanupId = Guid.NewGuid().ToString("N")[..12];',
            "var beforePids = CapturePidSnapshot(cleanupId, out var baselineComplete);",
            "using var scope = new TaskProcessScope(beforePids, baselineComplete, cleanupId);",
            "outcome = RunOneTaskCore(task, index, total, step,",
            "}, scope, out scriptExited);",
        )
        self.assertFalse(launch_calls(wrapper_raw))

        core_raw, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        core_code = compact(mask_csharp(core_raw, keep_strings=True))
        self.assert_ordered(
            core_code,
            "var launchedAt = DateTime.UtcNow.ToFileTimeUtc();",
            "process = ProcessLauncher.Start(fileName, arguments, workingDirectory, "
            "requireElevation: launchOkAp);",
            "TrackProcess(process);",
            "scope.Begin(process.Pid, launchedAt);",
            "started();",
        )
        start_position = core_code.index("ProcessLauncher.Start(")
        for handoff in (
            "TrackProcess(process);",
            "scope.Begin(process.Pid, launchedAt);",
        ):
            self.assertGreater(core_code.index(compact(handoff)), start_position)
        self.assertLess(
            core_code.index(compact("TrackProcess(process);")),
            core_code.index(compact("scope.Begin(process.Pid, launchedAt);")),
        )
        self.assertLess(
            core_code.index(compact("scope.Begin(process.Pid, launchedAt);")),
            core_code.find("started();", start_position),
        )

    def test_launch_exception_cleanup_unconfirmed_is_not_overwritten(self):
        core_raw, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        catch_raw, catch_masked, _ = catch_block_views(
            core_raw, core_masked, "catch (Exception ex)"
        )
        catch_code = compact(mask_csharp(catch_raw, keep_strings=True))
        self.assert_ordered(
            catch_code,
            'FailureLog.Write("script-runner.launch-process", ex, '
            "level: FailureLog.Level.Warning, localOnly: true);",
            "StopExternalLogTail(task);",
            "var detail = sourceRoot is not null && ex is "
            "System.ComponentModel.Win32Exception { NativeErrorCode: 2 }",
            '? "找不到 uv.exe。请安装 uv，确保它在 PATH 中，'
            '然后在一条龙源码目录执行 uv sync。" : ex.Message;',
            "if (ex is InvalidOperationException { InnerException: not "
            "System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } })",
            'Log($"任务「{name}」启动失败：{detail}");',
            'step.Cleanup.Record(new CleanupResult(false, "启动进程身份确认", '
            "windowDiagnostics.Id));",
            "return RunOutcome.CleanupUnconfirmed;",
            'var message = $"任务「{name}」启动失败，已跳过：{detail}";',
            "MarkTaskError(message, name);",
            'RaiseTaskCompleted(name, index, total, 0, "启动失败，已跳过", abnormal: true);',
            "return RunOutcome.Continue;",
        )

        identity_condition = (
            "ex is InvalidOperationException { InnerException: not "
            "System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } }"
        )
        identity_raw, _, _ = if_block_views(
            catch_raw, mask_csharp(catch_raw), identity_condition
        )
        identity_code = compact(mask_csharp(identity_raw, keep_strings=True))
        self.assertIn(compact("return RunOutcome.CleanupUnconfirmed;"), identity_code)
        self.assertIn(
            compact(
                'step.Cleanup.Record(new CleanupResult(false, "启动进程身份确认", '
                "windowDiagnostics.Id));"
            ),
            identity_code,
        )
        self.assertNotIn("MarkTaskError(", identity_code)
        self.assertNotIn("RaiseTaskCompleted(", identity_code)
        self.assertNotIn(compact("return RunOutcome.Continue;"), identity_code)

        wrapper_raw, _ = method_views(self.runner_raw, "RunOneTask")
        wrapper_masked = mask_csharp(wrapper_raw)
        when_raw, _, _ = catch_block_views(
            wrapper_raw,
            wrapper_masked,
            "catch (Exception error) when (scope.Started)",
        )
        when_code = compact(mask_csharp(when_raw, keep_strings=True))
        self.assert_ordered(
            when_code,
            'step.Cleanup.Record(new CleanupResult(false, "脚本监控异常", cleanupId));',
            'FailureLog.Write("script-cleanup.monitor-interrupted", error, cleanupId);',
            "throw;",
        )
        self.assertNotIn("MarkTaskError(", when_code)
        self.assertNotIn("RaiseTaskCompleted(", when_code)

        record_masked = method_views(self.runner_raw, "Record")[1]
        self.assertIn(
            compact(
                "if (!result.Confirmed) "
                "Interlocked.CompareExchange(ref _failure, result, null);"
            ),
            compact(record_masked),
        )
        resolve_masked = method_views(self.runner_raw, "Resolve")[1]
        resolve_code = compact(resolve_masked)
        self.assert_ordered(
            resolve_code,
            "if (Failure is not null) return RunOutcome.CleanupUnconfirmed;",
            "return stopRequested ? RunOutcome.StopRequested : outcome;",
        )

        run_core_raw, _ = method_views(self.runner_raw, "RunCore")
        run_core_code = compact(mask_csharp(run_core_raw, keep_strings=True))
        self.assertIn(
            compact(
                """outcome = step.Cleanup.Resolve(RunOutcome.Continue, _stopRequested);
                if (outcome != RunOutcome.CleanupUnconfirmed)
                {
                    var message = $"任务「{task.DisplayName}」执行异常：{ex.Message}";
                    Log(message);
                    MarkTaskError(message, task.DisplayName);
                    step.Completion = new(0, "执行异常", true);
                }"""
            ),
            run_core_code,
        )

    def test_launch_guard_does_not_depend_on_whole_run_learning_or_cleanup_scope(self):
        service_masked = mask_csharp(self.service_raw, keep_interpolations=True)
        for forbidden in (
            "_learnedImageNames",
            "_scriptDescendants",
            "_candidateProcesses",
            "CleanupForStop",
            "BuildCleanupPlan",
            "CleanupTargets",
            "TaskProcessScope",
            "TaskCleanupService",
            "TaskProcessTracker",
            "PinnedProcesses",
            "ProcessLauncher",
            "Process.Start",
        ):
            self.assertNotIn(forbidden, service_masked, forbidden)

        _, core_masked = method_views(self.runner_raw, "RunOneTaskCore")
        core_code = compact(core_masked)
        preparation = core_code.index("varpreparation=ScriptLaunchService.Prepare(")
        start_position = core_code.index("ProcessLauncher.Start(")
        started_position = core_code.find("started();", start_position)
        self.assertGreaterEqual(started_position, 0)
        launch_segment = core_code[preparation:started_position + len("started();")]
        for forbidden in (
            "_learnedImageNames",
            "_scriptDescendants",
            "_candidateProcesses",
            "CleanupForStop",
            "BuildCleanupPlan",
            "CleanupTargets",
            "_tasks",
            "_currentProcesses",
            "LearnScriptDescendants",
        ):
            self.assertNotIn(forbidden, launch_segment, forbidden)

    def test_starter_count_uses_executable_tokens_including_interpolation(self):
        ordinary = "ProcessLauncher.Start(fileName, arguments, workingDirectory, requireElevation: launchOkAp)"
        spaced = "ProcessLauncher /* qualifier */ . Start (fileName, arguments, workingDirectory, requireElevation: launchOkAp)"
        original = self.runner_raw
        self.assertEqual(original.count(ordinary), 1)
        formatted = original.replace(ordinary, spaced)
        guard = self.test_failure_or_ready_without_plan_never_reaches_process_launcher
        marker = "            process = " + spaced + ";"
        self.assertEqual(formatted.count(marker), 1)
        # Non-executable lookalikes and C# trivia are valid.
        decoy = '            var note = $"ProcessLauncher.Start( {0:ProcessLauncher.Start(} ";'
        with patch.object(type(self), "runner_raw", formatted.replace(marker, decoy + "\n" + marker)):
            guard()
        for duplicate in ("_ = " + spaced + ";", 'var info = $"{' + spaced + '}";',
                          'var info = $$"""the call: {{' + spaced + '}}""";'):
            with self.subTest(duplicate=duplicate[:18]):
                changed = formatted.replace(marker, duplicate + "\n" + marker)
                with patch.object(type(self), "runner_raw", changed), self.assertRaises(AssertionError):
                    guard()

    def test_in_memory_counterexamples_are_rejected(self):
        mutations = [
            (
                "service_raw", "其他准备路径不得新增默认日志写入",
                [("var scriptText = (request.ScriptPath ?? string.Empty).Trim();",
                  'FailureLog.Write("unreviewed.sample"); var scriptText = (request.ScriptPath ?? string.Empty).Trim();')],
                "test_prepare_order_and_all_statuses",
            ),
            (
                "service_raw", "探测诊断不得变成默认写入",
                [(
                    'if (FailureLog.HandledRouteTraceEnabled)\n'
                    '                FailureLog.Write("catch-route.delegated.script-launch-service.probe-file.2d213d05", handledRoute: true);',
                    'FailureLog.Write("catch-route.delegated.script-launch-service.probe-file.2d213d05", handledRoute: true);'
                )],
                "test_prepare_order_and_all_statuses",
            ),
            (
                "service_raw", "探测失败不得在保留原异常前提前返回",
                [("            error = ex;\n            return false;",
                  "            return false;\n            error = ex;")],
                "test_prepare_order_and_all_statuses",
            ),
            (
                "service_raw", "探测失败不得返回成功",
                [("            error = ex;\n            return false;",
                  "            error = ex;\n            return true;")],
                "test_prepare_order_and_all_statuses",
            ),
            (
                "runner_raw", "失败分支不得脱离 if",
                [("if (!preparation.Ready || preparation.Plan is not { } plan)",
                  "if (!preparation.Ready || preparation.Plan is not { } plan);")],
                "test_failure_or_ready_without_plan_never_reaches_process_launcher",
            ),
            (
                "runner_raw", "失败分派不得增加可跳过的条件",
                [("switch (preparation.Status)", "if (task.UseArgs) switch (preparation.Status)")],
                "test_failure_or_ready_without_plan_never_reaches_process_launcher",
            ),
            (
                "runner_raw",
                "删除 Plan 空检查",
                [
                    (
                        "if (!preparation.Ready || preparation.Plan is not { } plan)",
                        "if (!preparation.Ready)",
                    )
                ],
                "test_failure_or_ready_without_plan_never_reaches_process_launcher",
            ),
            (
                "service_raw",
                "交换 worker/entry 路径",
                [
                    (
                        r'var workerPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\python\pythonw.exe");',
                        r'var workerPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\working\main.py");',
                    ),
                    (
                        r'var entryPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\working\main.py");',
                        r'var entryPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\python\pythonw.exe");',
                    ),
                ],
                "test_plan_fields_and_fallback_working_directory_are_fully_mapped",
            ),
            (
                "service_raw",
                "交换 worker/entry 失败诊断",
                [
                    (
                        "!workerFound ? workerError : entryError,\n"
                        "                    !workerFound ? workerPath : entryPath);",
                        "!workerFound ? entryError : workerError,\n"
                        "                    !workerFound ? entryPath : workerPath);",
                    )
                ],
                "test_plain_onedragon_and_okap_launch_flags",
            ),
            (
                "service_raw",
                "错误 fallback 工作目录",
                [
                    (
                        "sourceRoot ?? Path.GetDirectoryName(scriptPath) ?? "
                        "request.FallbackWorkingDirectory",
                        "sourceRoot ?? Path.GetDirectoryName(scriptPath) ?? string.Empty",
                    )
                ],
                "test_plan_fields_and_fallback_working_directory_are_fully_mapped",
            ),
            (
                "runner_raw",
                "提前启动进程",
                [
                    (
                        "        var preparation = ScriptLaunchService.Prepare(",
                        '        var premature = ProcessLauncher.Start("cmd.exe", "", "", '
                        "requireElevation: false);\n"
                        "        var preparation = ScriptLaunchService.Prepare(",
                    )
                ],
                "test_failure_or_ready_without_plan_never_reaches_process_launcher",
            ),
            (
                "runner_raw",
                "先 Begin 后 Track",
                [
                    (
                        "        TrackProcess(process);\n"
                        "        scope.Begin(process.Pid, launchedAt);",
                        "        scope.Begin(process.Pid, launchedAt);\n"
                        "        TrackProcess(process);",
                    )
                ],
                "test_scope_and_pid_baseline_precede_core_and_handoff_is_ordered",
            ),
            (
                "runner_raw",
                "身份不可靠当普通跳过",
                [
                    (
                        '                step.Cleanup.Record(new CleanupResult(false, '
                        '"启动进程身份确认", windowDiagnostics.Id));\n'
                        "                return RunOutcome.CleanupUnconfirmed;",
                        '                step.Cleanup.Record(new CleanupResult(false, '
                        '"启动进程身份确认", windowDiagnostics.Id));\n'
                        "                return RunOutcome.Continue;",
                    )
                ],
                "test_launch_exception_cleanup_unconfirmed_is_not_overwritten",
            ),
            (
                "service_raw",
                "一条龙工作目录退回脚本目录",
                [
                    (
                        "var workingDirectory = sourceRoot ?? "
                        "Path.GetDirectoryName(scriptPath) ?? request.FallbackWorkingDirectory;",
                        "var workingDirectory = Path.GetDirectoryName(scriptPath) ?? "
                        "sourceRoot ?? request.FallbackWorkingDirectory;",
                    )
                ],
                "test_plan_fields_and_fallback_working_directory_are_fully_mapped",
            ),
            (
                "runner_raw",
                "丢弃 Plan 工作目录字段映射",
                [
                    (
                        "        var workingDirectory = plan.WorkingDirectory;",
                        "        var workingDirectory = plan.OkApWorkerPath;",
                    )
                ],
                "test_plan_fields_and_fallback_working_directory_are_fully_mapped",
            ),
        ]

        for attribute, label, replacements, test_name in mutations:
            with self.subTest(mutation=label):
                self.assert_mutation_rejected(
                    attribute, label, replacements, test_name
                )


if __name__ == "__main__":
    unittest.main()
