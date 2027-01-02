"""P10 offline wiring checks. Read C# sources only, never logs or model assets.

RunnerMemoryChecks exercises individual projections and shutdown. These checks
cover the handoffs between producers, shared sessions, caches and the host.

P10 boundary: a screenshot belongs to a raw rule error. Model output only adds
summaries; model mode, model failure and model "no anomaly" results must keep
the rule capture id in exactly one canonical archive finding, while projected
rows drop the agent's model-trigger token (CaptureTail). Raw seq stays on the
arrival side and projected seq stays on the host side.
"""

from dataclasses import dataclass, replace
from functools import cache
import hashlib
import json
from pathlib import Path
import re
import sys
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import patch


APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
HOST = "ViewModels/MainViewModel"
FEEDBACK = 'Application/Feedback/RunLogFeedback'
DETAIL = "Views/StatsPage.ErrorLog"


@dataclass(frozen=True)
class _CacheIdentity:
    structure: int
    adapter: str
    parse: str
    render: str
    model: str

    def key(self) -> str:
        return json.dumps({
            "StructureVersion": self.structure,
            "AdapterRuleRevision": self.adapter,
            "ParseRuleRevision": self.parse,
            "RenderRuleRevision": self.render,
            "ModelIdentity": self.model,
        }, separators=(",", ":"), ensure_ascii=False)


def _scan_hit(scan, expected: _CacheIdentity, current_anchor: str) -> bool:
    if not scan or scan.get("rules") is None:
        return False
    return scan["rules"] == expected.key() and scan.get("anchor") == current_anchor


def _live_hit(row, expected: _CacheIdentity) -> bool:
    if not row:
        return False
    return row.get("model") == expected.model and row.get("identity") == expected.key()


def _has_source_revision(informational: str | None) -> bool:
    text = (informational or "").strip()
    separator = text.find("+")
    if separator <= 0 or separator == len(text) - 1:
        return False
    for token in re.split(r"[+._-]", text[separator + 1:]):
        if not 7 <= len(token) <= 64 or not re.fullmatch(r"[0-9a-fA-F]+", token):
            continue
        if re.search(r"[a-fA-F]", token) or len(token) >= 40:
            return True
    return False


def _build_identity(informational: str | None, process_nonce: str) -> str:
    return informational.strip() if _has_source_revision(informational) else "unknown-build-" + process_nonce


def _label_mapping_key(files: dict[str, bytes]) -> str:
    digest = hashlib.sha256()
    for relative in sorted(files, key=str.casefold):
        content = files[relative]
        digest.update(f"{relative.replace(chr(92), '/')}\0{len(content)}\0".encode())
        digest.update(content)
    return digest.hexdigest()


def _project_live_findings(live_rows: list[dict], scan_rows: list[dict]) -> list[str]:
    recorded = {row["offset"] for row in live_rows if row["complete"]}
    findings = [finding for row in live_rows for finding in row["errors"]]
    findings.extend(finding for finding in scan_rows if finding["offset"] not in recorded)
    seen = set()
    result = []
    for finding in findings:
        key = (finding["offset"], finding["index"])
        if key in seen:
            continue
        seen.add(key)
        result.append(finding["error"])
    return result


@cache
def source(name: str) -> str:
    root = APP if "/" in name else APP / "Services"
    text = (root / f"{name}.cs").read_text(encoding="utf-8-sig")
    return re.sub(r"(?m)^[ \t]*//.*$", "", text)


def member(file: str, name: str) -> str:
    """Select one block member by declaration and matching indentation, including nested types."""
    code = source(file)
    headers = list(re.finditer(
        rf"^( +)(?:private|internal|public) [^;={{\n]*?\b{re.escape(name)}(?:<\w+>)?(?=\(|[ \t]*$)",
        code, re.MULTILINE))
    if len(headers) != 1:
        raise AssertionError(f"Expected one declaration for {file}.{name}, found {len(headers)}")
    header = headers[0]
    indent = header.group(1)
    opening = re.compile(rf"[^;{{}}]*\n{indent}{{").match(code, header.end())
    if opening is None:
        raise AssertionError(f"Expected a block body for {file}.{name}")
    start = opening.end()
    end = code.index(f"\n{indent}}}", start)
    return " ".join(code[start:end].split())


class LogLifecycleChecks(unittest.TestCase):
    def assert_ordered(self, body: str, *steps: str) -> None:
        cursor = 0
        for step in steps:
            position = body.find(step, cursor)
            self.assertGreaterEqual(position, 0, f"Missing or out of order: {step}")
            cursor = position + len(step)

    def test_local_and_agent_inputs_keep_the_rule_projection_for_fallback(self):
        self.assert_ordered(member("ExternalLogTail", "AddLine"),
                            "ExternalLogFilter.Parse(raw,", "_pipeline.Append(line, raw,")
        self.assert_ordered(member("ExternalLogTail", "Read"), "ReadFile(file, result,",
                            "_panelQueue.Add(false, line, _pipeline.ClassifyPanel(line,", "_panelQueue.Drain(")
        self.assert_ordered(member("AgentLogProjector", "Project"), "frame.Message", "ExternalLogFilter.Parse(raw,",
                            "pipeline.Append(parsed, raw,", "_pending.Add(frame, line, pipeline.ClassifyPanel(line,",
                            "_pending.Drain(")
        self.assert_ordered(member("ExternalLogPipeline", "ClassifyPanel"), "PrepareClassification(",
                            "catch (Exception", "return Task.FromResult(line);")

    def test_panel_distinguishes_adapter_nodes_model_misses_and_hidden_candidates(self):
        self.assert_ordered(member("ExternalLogPipeline", "PrepareClassification"),
                            "session is null ? null : new TaskLogPanel(", "ObservePanelAsync(panel.Prepare(",
                            ": Task.FromResult(line)")
        self.assert_ordered(member("TaskLogPanel", "Prepare"), "if (line.Kind == ExternalLogKind.Node)",
                            "return Task.FromResult(WithAnalysis(line, line.Text))", "return ResolveAsync(")
        self.assert_ordered(member("TaskLogPanel", "ResolveAsync"), "await _classify(input)",
                            "null when original.ModelOnly => new ExternalLogLine", "NodeText = archive",
                            "null => original,")

    def test_rule_owned_failures_and_warnings_short_circuit_before_the_model(self):
        kinds = ("TaskFail", "NodeFail", "Warn")
        guard = ("if (line.Kind is ExternalLogKind.TaskFail or "
                 "ExternalLogKind.NodeFail or ExternalLogKind.Warn)")
        short_circuit = "return Task.FromResult(WithAnalysis(line, line.Text));"
        prepare = member("TaskLogPanel", "Prepare")
        resolve = member("TaskLogPanel", "ResolveAsync")
        panel = source("TaskLogPanel")

        def validate(current_prepare: str, current_resolve: str, current_panel: str) -> None:
            self.assert_ordered(
                current_prepare,
                "if (line.Kind == ExternalLogKind.Node)",
                short_circuit,
                'if (text.Length == 0 || text.StartsWith("关键字命中：", StringComparison.Ordinal) || '
                "Technical.IsMatch(text) || StackFrame.IsMatch(text) || Secret.IsMatch(text) || "
                "BareInput.IsMatch(text))",
                guard,
                short_circuit,
                "if (line.Kind == ExternalLogKind.TaskStart)",
                "if (line.Kind == ExternalLogKind.TaskDone)",
                "if (!Human.IsMatch(text) && !GameEvidence.IsMatch(text))",
                "return ResolveAsync(",
            )
            self.assertIn(
                "Text = text, NodeText = original.NodeText, Raw = original.Raw, Level = original.Level,",
                current_panel,
            )
            self.assertIn(
                "Text = text, NodeText = archive, Raw = original.Raw, Level = original.Level,",
                current_panel,
            )
            self.assertNotIn("NodeText = original.Raw", current_panel)
            self.assert_ordered(
                current_resolve,
                "await _classify(input)",
                "if (boundary is not null)",
                "2 => Create(original, archive, text, ExternalLogKind.Notice),",
                '4 when !isOk && !Conditional.IsMatch(text) => '
                'Create(original, archive, "✘ " + text, ExternalLogKind.TaskFail, text),',
                '5 => Create(original, archive, "⚠ " + text, ExternalLogKind.Warn),',
            )

        validate(prepare, resolve, panel)

        for kind in kinds:
            remaining = " or ".join(f"ExternalLogKind.{item}" for item in kinds if item != kind)
            changed = prepare.replace(guard, f"if (line.Kind is {remaining})")
            self.assertNotEqual(prepare, changed)
            with self.subTest(mutation=f"drop-{kind}-short-circuit"), self.assertRaises(AssertionError):
                validate(changed, resolve, panel)

        without_short_circuit = prepare.replace(f"{guard} {short_circuit}", "")
        self.assertNotEqual(prepare, without_short_circuit)
        with self.subTest(mutation="delete-all-rule-kind-short-circuits"), self.assertRaises(AssertionError):
            validate(without_short_circuit, resolve, panel)

        exception_clear = resolve.replace(
            "var judgment = await _classify(input).ConfigureAwait(false);",
            "try { var judgment = await _classify(input).ConfigureAwait(false); } "
            "catch { return Create(original, archive, string.Empty, original.Kind); }",
        )
        self.assertNotEqual(resolve, exception_clear)
        with self.subTest(mutation="model-exception-clears-rule-event"), self.assertRaises(AssertionError):
            validate(without_short_circuit, exception_clear, panel)

        failure_label = ('4 when !isOk && !Conditional.IsMatch(text) => '
                         'Create(original, archive, "✘ " + text, ExternalLogKind.TaskFail, text),')
        for downgraded_kind in ("Notice", "Warn"):
            downgraded = resolve.replace(
                failure_label,
                '4 when !isOk && !Conditional.IsMatch(text) => '
                f'Create(original, archive, text, ExternalLogKind.{downgraded_kind}),',
            )
            self.assertNotEqual(resolve, downgraded)
            with self.subTest(mutation=f"model-label-downgrades-failure-to-{downgraded_kind}"), \
                    self.assertRaises(AssertionError):
                validate(prepare, downgraded, panel)

        raw_archive = panel.replace(
            "Text = text, NodeText = original.NodeText, Raw = original.Raw",
            "Text = text, NodeText = original.Raw, Raw = original.Raw",
        )
        self.assertNotEqual(panel, raw_archive)
        with self.subTest(mutation="raw-overwrites-archive"), self.assertRaises(AssertionError):
            validate(prepare, resolve, raw_archive)

    def test_stale_model_results_cannot_replace_display_rules(self):
        self.assert_ordered(member("ExternalLogPipeline", "ObservePanelAsync"), "if (output.AnalysisComplete)",
                            "output.AnalysisModelIdentity = session.Identity", "output.AnalysisModelGeneration = session.Generation")
        self.assert_ordered(member("TaskLogPanel", "Drain"),
                            "!TaskLogModel.IsCurrentAnalysis(output.AnalysisModelIdentity, output.AnalysisModelGeneration)",
                            "output = item.Original;", "if (output.ModelOnly)", "NodeText = output.ArchiveText",
                            "output.DisplayOverride = item.Original.DisplayOverride;", "emit(item.Value, output)")
        self.assertIn("identity == Identity && generation == Generation", source("TaskLogModel"))

    def test_archive_body_is_independent_of_panel_visibility_and_analysis_ledger(self):
        self.assertIn('_logFeedback.OnExternalLogLine(session, item)', member(HOST, 'StartLocalRunCore'))
        self.assertIn('TaskLogModel.IsCurrentAnalysis, ExternalLogFilter.ShouldArchive', source(FEEDBACK))
        self.assertIn('TaskLogFindings.Append(', source(FEEDBACK))
        self.assert_ordered(member(FEEDBACK, "OnExternalLogLine"), "shouldArchive(", 'omitted % 500 == 0',
                            "ExternalLogText(item.Line.ArchiveText,", "archive(ExternalLogStore.LocalChannelTag,",
                            "if (item.Line.PanelText.Length == 0) return;")
        shape = member("AgentLogProjector", "Shape")
        self.assertIn("Message = line.PanelText", shape)
        self.assertIn("ArchiveMessage = line.ArchiveText", shape)
        self.assert_ordered(member(FEEDBACK, "ArchiveChannelLog"), "shouldArchive(",
                            "log.ArchiveMessage ?? log.Message", "archive(channel, time,")
        self.assert_ordered(member(FEEDBACK, 'OnExternalLogLine'), '_localLiveLogs.Enqueue(', '_localLiveLogs.Count > 4000',
                            '_localLiveLogs.TryDequeue(', 'Schedule(item.RunId, false)')
        self.assert_ordered(member(FEEDBACK, 'Drain'), 'i < 500', 'display(entry.Session, entry.Item, text)',
                            'finally', 'Volatile.Write(ref _pending, 0)', 'Schedule(next.Item.RunId, true)')
        self.assert_ordered(member("TaskLogFindings", "Append"), "lock (WriteLock)", "offset = stream.Position",
                            "stream.Write(bytes)", "stream.Flush()", "if (analyzed || findings.Count > 0)",
                            "new LiveRow(offset, offset + bytes.Length, analyzed, RowSignature(row)", "events.Write(")

    def test_shared_session_is_lazy_and_only_the_last_disposal_stops_it(self):
        acquire = member("TaskLogModel", "Acquire")
        self.assert_ordered(acquire, "lock (SessionLock)", "_users++", "return new Usage()")
        self.assertNotRegex(acquire, r"new Session\b|GetWorkerAsync|StartAsync|ActiveSession")
        self.assert_ordered(member("TaskLogModel", "ActiveSession"), "lock (SessionLock)",
                            "_disposed || !_enabled || _importing", "_current.Identity != manifest.Identity",
                            "StopSession()", "return _current ??= new Session(_stopping, manifest, Generation)")
        self.assert_ordered(member("TaskLogModel", "GetWorkerAsync"), "lock (_gate)",
                            "if (_worker is not null) return _worker;", "return _worker = Task.Run(",
                            "await predecessor", "TaskLogModelProcess.StartAsync(")
        self.assert_ordered(member("TaskLogModel", "Dispose"), "lock (SessionLock)", "if (_disposed) return;",
                            "_disposed = true;", "if (--_users == 0) StopSession();")
        self.assert_ordered(member("TaskLogModel", "StopSession"), "_current = null;",
                            "Interlocked.Increment(ref _generation)", "_stopping = session.StopAsync()")
        self.assert_ordered(member("TaskLogModel", "StopAsync"), "_stop.Cancel()", "await worker", "process?.Dispose()")
        self.assert_ordered(member("TaskLogModelProcess", "Dispose"), "Abort();", "_child.WaitForExit(",
                            "finally", "DisposeResource(_child,", "DisposeResource(_verifiedFiles,")

    def test_live_idle_timer_requires_a_full_quiet_window_and_current_session(self):
        model = "TaskLogModel"
        self.assert_ordered(member(model, "CheckReadyAsync"), "BeginActivity();", "GetWorkerAsync()",
                            "finally", "EndActivity();")
        self.assert_ordered(member(model, "EndActivity"), "lock (SessionLock)",
                            "_idle.Leave(Environment.TickCount64)", "!ReferenceEquals(_current, this)",
                            "new System.Threading.Timer", "_idleTimer.Change(IdleState.DelayMs, Timeout.Infinite)")
        self.assert_ordered(member(model, "ExpireIdle"), "lock (SessionLock)",
                            "!ReferenceEquals(_current, this)", "_idle.Remaining(Environment.TickCount64)",
                            "if (remaining < 0) return", "if (remaining > 0) _idleTimer.Change", "else StopSession()")
        self.assert_ordered(member(model, "StopSession"), "_current = null;", "session.CancelIdleTimerLocked()",
                            "Interlocked.Increment(ref _generation)", "_stopping = session.StopAsync()")
        self.assert_ordered(member(model, "CancelIdleTimerLocked"), "_idleTimer?.Dispose()", "_idleTimer = null")
        self.assertIn("BeginActivity();", (APP / "Services/TaskLogModel.cs").read_text(encoding="utf-8-sig")
                      .split("ClassifyAsync(TaskLogModelInput input,", 1)[1])

    def test_idle_retirement_cannot_resurrect_old_generation(self):
        model = "TaskLogModel"
        self.assert_ordered(member(model, "ExpireIdle"), "!ReferenceEquals(_current, this)",
                            "_idle.Remaining(Environment.TickCount64)", "else StopSession()")
        self.assert_ordered(member(model, "GetWorkerAsync"), "lock (_gate)",
                            "_stop.IsCancellationRequested", "return Task.FromResult", "if (_worker is not null)")
        scoring = (APP / "Services/TaskLogModel.cs").read_text(encoding="utf-8-sig").split(
            "ClassifyAsync(TaskLogModelInput input,", 1)[1].split("public async Task<int?>", 1)[0]
        self.assert_ordered(scoring, "_stop.IsCancellationRequested || cancellation.IsCancellationRequested",
                            "BeginActivity();", "Interlocked.Increment(ref _queued)", "GetWorkerAsync()",
                            "await worker.ScoreAsync(", "finally", "EndActivity();")
        self.assertNotIn("ActiveSession", scoring, "stale requests must not cross into the replacement worker")

    def test_live_consumers_release_their_own_usage(self):
        self.assertIn("if (analyzePanel) _modelUsage = TaskLogModel.Acquire()", member("ExternalLogTail", "ExternalLogTail"))
        self.assert_ordered(member("ScriptRunner", "ExternalLogTailLoopAsync"), "ReadExternalLog(state, final: true)",
                            "finally", "state.Tail.Dispose()")
        self.assert_ordered(member("ExternalLogTail", "Dispose"), "_panelQueue.Clear()", "_modelUsage?.Dispose()")
        self.assert_ordered(member("AgentSessionGateway", "HandleIncomingFrame"), "case LogFrame log:",
                            "log.Seq <= _rawLogSeq", "ModelUsage: null", "projector.ModelUsage = TaskLogModel.Acquire()")
        self.assertIn("session.MarkCompletionReported()", member("RunBatch", "TryComplete"))
        self.assertIn("_gateway.EndLogAnalysis(commandId)", member("RdpChannelSession", "MarkCompletionReported"))
        self.assert_ordered(member("AgentSessionGateway", "EndLogAnalysis"), "!string.Equals(commandId, _currentId,",
                            "_analyzeLogs = false", "ReleaseLogModel(_logProjector)")
        self.assertIn("if (!_server.IsOnline) ReleaseLogModel(_logProjector)", member("AgentSessionGateway", "TryReadLiveLogs"))
        self.assert_ordered(member("AgentSessionGateway", "ReleaseLogModel"), "var usage = projector.ModelUsage",
                            "projector.ModelUsage = null", "usage?.Dispose()")

    def test_rule_events_drive_screenshots_without_model_inference(self):
        capture = member("ExternalLogTail", "AddLine")
        self.assert_ordered(
            capture,
            "var fresh =",
            "ExternalLogFilter.IsScreenshotError(raw)",
            "RawErrorCaptureId = captureId",
            "_pipeline.Append(line, raw,",
            "var claimed = false;",
            "var canonical = !claimed && captureId.Length > 0",
            "ExternalLogFilter.CanClaimCapture(projected, projected.Text)",
            "projected.ErrorCaptureId = canonical ? captureId : string.Empty;",
            "if (canonical) claimed = true;",
        )
        self.assertNotIn("_captureModelErrors", capture)
        self.assertNotRegex(capture, r"AnalysisErrors|AnalysisModel")
        self.assertIn("projected.CanCaptureError = canonical;", capture)

        panel = source("TaskLogPanel")
        self.assertNotRegex(panel, r"CanCaptureError\s*=\s*true")
        self.assertGreaterEqual(panel.count("CanCaptureError = original.CanCaptureError"), 3)
        self.assertNotRegex(panel, r"ErrorCaptureId\s*=\s*(?:Guid|_|line\.|new\b)")

        projector = source("AgentLogProjector")
        self.assertNotIn("_lastCaptureSourceSeq", projector)
        self.assertNotIn("line.AnalysisErrors.Count", projector)
        shape = member("AgentLogProjector", "Shape")
        self.assertIn("CaptureTail = 0", shape)
        self.assertNotIn("template.CaptureTail", shape)
        self.assertNotIn("RawCaptureId = template.RawCaptureId", shape)
        self.assert_ordered(shape, "ClaimRuleCapture(template, line)", "RawCaptureId = rawCaptureId")
        claim = member("AgentLogProjector", "ClaimRuleCapture")
        self.assertIn('ShouldArchive(line.Level) && (text.Length > 0 || line.ArchiveText.Length > 0)', source('ExternalLogFilter'))
        self.assert_ordered(
            claim,
            "template.RawCaptureId.Length == 0",
            "!ExternalLogFilter.CanClaimCapture(line, line.PanelText)",
            "return _capturedSources.TryAdd(template, CapturedSourceMarker);",
        )
        self.assertIn("ConditionalWeakTable<LogFrame, object> _capturedSources", projector)
        self.assertIn("static readonly object CapturedSourceMarker = new();", projector)
        self.assertNotIn("HashSet<LogFrame>", projector)
        self.assertIn("_capturedSources.Clear();", member("AgentLogProjector", "Reset"))
        self.assert_ordered(
            member("AgentSessionGateway", "EnqueueProjected"),
            "if (_logProjector is not null) frame.CaptureTail = 0;",
            "frame.Seq = ++_maxLogSeq;",
        )

        rule_capture = member("AgentSessionGateway", "TryRequestRuleErrorCaptureLocked")
        self.assert_ordered(
            rule_capture,
            "if (!_captureModelErrors || log.CaptureTail == 0",
            "ExternalLogFilter.IsScreenshotError(log.Message ?? string.Empty)",
            "_server.SendLogErrorCapture(",
            "log.RawCaptureId = captureId;",
        )
        self.assertNotRegex(rule_capture, r"AnalysisErrors|TaskLogModel|TryCaptureModelLogError")
        self.assertIn("log.Seq <= _lastRuleCaptureRawSeq", rule_capture)
        self.assert_ordered(
            member("AgentSessionGateway", "HandleIncomingFrame"),
            "_rawLogSeq = log.Seq;",
            "TryRequestRuleErrorCaptureLocked(log);",
            "if (_analyzeLogs",
            "ProjectIncomingLog(log)",
        )

        command = member("AgentSessionGateway", "WriteCommandCore")
        self.assertIn("EnableModelLogErrorScreenshot = command.EnableModelLogErrorScreenshot", command)
        self.assertIn("captureModelErrors: captureModelErrors", member("ExternalLogTail", "ExternalLogTail"))

    def test_gateway_confirmed_setup_failure_is_archive_only_until_new_setup_succeeds(self):
        command = member("AgentSessionGateway", "WriteCommandCore")
        self.assert_ordered(command, "sent = _server.SendCommand(", "if (sent)",
                            "_logSetupDegraded = true;", "onTransportWritten?.Invoke();",
                            "ResetStatus(command.Id);", "_logProjector.ConfigureTasks(",
                            "_logProjector.SetKeywords(", "_analyzeLogs = command.Tasks.Any(",
                            "_logSetupDegraded = false;")
        self.assertEqual(source("AgentSessionGateway").count("_logSetupDegraded = false;"), 1)
        incoming = member("AgentSessionGateway", "HandleIncomingFrame")
        self.assert_ordered(incoming, "log.Seq <= _rawLogSeq", "_rawLogSeq = log.Seq;",
                            "if (_logSetupDegraded) { EnqueueProjected(ArchiveOnlyAfterSetupFailure(log)); break; }",
                            "TryRequestRuleErrorCaptureLocked(log);", "TaskLogModel.Acquire()",
                            "ProjectIncomingLog(log)")
        tick = member("AgentSessionGateway", "TryReadLiveLogs")
        self.assert_ordered(tick, "if (!_logSetupDegraded && _logProjector is not null",
                            "_logProjector.Tick(", "if (!_server.IsOnline) ReleaseLogModel(_logProjector);")
        archived = member("AgentSessionGateway", "ArchiveOnlyAfterSetupFailure")
        for token in ("Id = frame.Id", "TaskName = frame.TaskName", "Level = frame.Level",
                      "ArchiveMessage = frame.Message", "Message = string.Empty",
                      "Kind = string.Empty", "Compact = false", "IsAbnormal = false",
                      "AnalysisErrors = Array.Empty<AnalyzedTaskError>()", "AnalysisComplete = false",
                      "AnalysisModelIdentity = string.Empty", "AnalysisModelGeneration = 0",
                      "CaptureTail = 0", "RawCaptureId = string.Empty", "CaptureConnectionGeneration = null"):
            self.assertIn(token, archived)
        self.assertNotIn("EndRawLogArchive", archived)
        fixture = (Path(__file__).resolve().parent / "Yomori.LogChecks/AgentSessionGatewayFaultOrderingChecks.cs").read_text(encoding="utf-8-sig")
        self.assertEqual(fixture.count("await VerifyDegradedLogAsync("), 2)
        self.assertEqual(fixture.count("await VerifyRecoveredLogAsync("), 2)
        self.assertIn("resetFault.ProjectCalls == 0", fixture)
        self.assertIn("observed.RawCaptureId == capture!.CaptureId", fixture)

    def test_model_capture_entry_is_disabled_and_rule_findings_survive_model_misses(self):
        gateway = source("AgentSessionGateway")
        self.assertNotIn("_lastModelCaptureSeq", gateway)
        compatibility = member("AgentSessionGateway", "TryCaptureModelLogError")
        self.assertIn("return null;", compatibility)
        self.assertNotIn("SendLogErrorCapture", compatibility)
        self.assertNotRegex(compatibility, r"AnalysisErrors|_lastRuleCaptureRawSeq|log\.Seq")

        host = source(HOST)
        self.assertNotRegex(host, r"TryCaptureModelLogError\s*\(")
        self.assertNotIn("dispatch.capture-model-log-error", host)

        poll = member(HOST, "PollChannelAsync")
        self.assert_ordered(poll, "session.ReadPollSnapshot(", "ArchiveChannelLog(channel, commandId, log, captureModelErrors)")
        archive = member(FEEDBACK, "ArchiveChannelLog")
        self.assert_ordered(
            archive,
            "var modelErrors =",
            "BuildCaptureFindings(",
            "log.RawCaptureId",
            "archive(channel, time,",
        )
        self.assertIn("modelErrors || string.IsNullOrEmpty(log.AnalysisModelIdentity)", archive)
        self.assertNotIn("TryCaptureModelLogError", archive)

        local = member(FEEDBACK, "OnExternalLogLine")
        self.assert_ordered(
            local,
            "item.Line.ArchiveText",
            "item.Line.AnalysisErrors",
            "BuildCaptureFindings(",
            "item.Line.ErrorCaptureId",
            "archive(ExternalLogStore.LocalChannelTag,",
        )
        self.assertNotIn("hasModelCapture", local)
        self.assertIn("modelErrors || string.IsNullOrEmpty(item.Line.AnalysisModelIdentity)", local)

        findings = member(FEEDBACK, "BuildCaptureFindings")
        self.assert_ordered(
            findings,
            "if (analysisErrors.Count > 0 && (includeAnalysis || captureId.Length > 0))",
            "TaskLogFindings.FromAnalysis(",
            "if (captureId.Length == 0) return Array.Empty<TaskLogFindings.Finding>();",
            "new TaskLogFindings.Finding(0, time, taskName, ruleText, captureId, runId)",
        )
        self.assertIn('string.IsNullOrWhiteSpace(fallbackText) ? "日志报错"', findings)

    def test_old_agent_model_setting_falls_back_to_rule_screenshot(self):
        dispatch = member(HOST, "RunChannelCoreAsync")
        self.assert_ordered(
            dispatch,
            "if (gateway is not AgentSessionGateway modelGateway || !modelGateway.Server.SupportsModelLogErrorCapture)",
            "modelLogErrorScreenshot = false;",
            "logErrorScreenshot = true;",
            "if (logErrorScreenshot && (gateway is not AgentSessionGateway agentGateway ||",
            "EnableLogErrorScreenshot = logErrorScreenshot,",
            "EnableModelLogErrorScreenshot = modelLogErrorScreenshot,",
        )
        self.assertNotIn("模型确认异常后才会保存报错截图", dispatch)
        local = member(HOST, "StartLocalRunCore")
        self.assertIn("原始日志规则仍会触发报错截图", local)
        self.assertNotIn("模型确认异常后才会保存报错截图", local)

    def test_twelve_hex_rule_capture_is_not_model_or_hidden(self):
        read = member("RuntimeStatsScreenshots", "Read")
        self.assertIn('var model = origin == "model_";', read)
        self.assertIn('var raw = origin == "raw_" || match.Groups["nanos"].Success || bridge && id.Length == 12;', read)
        self.assertNotIn('model = origin == "model_" || bridge', read)
        self.assertNotIn('bridge && id.Length == 12 && !match.Groups["nanos"].Success', read)
        legacy = member("RuntimeStatsScreenshots", "LegacyPoints")
        self.assertIn("if (shot.Model ||", legacy)
        self.assertNotIn("shot.Raw", legacy)
        attach = member("RuntimeStatsScreenshots", "Attach")
        self.assertIn("byId = logShots.ToLookup(shot => shot.Id", attach)
        self.assertIn("if (matches.Length == 1 && used.Add(matches[0].Path))", attach)

    def test_model_failures_fall_back_to_rule_projection(self):
        self.assert_ordered(
            member("TaskLogPanel", "Drain"),
            "status == TaskStatus.RanToCompletion ? item.Output.Result : item.Original;",
            "emit(item.Value, output)",
        )
        model = source("TaskLogModel")
        self.assertIn("catch (Exception ex) when (TaskLogModelProcess.IsRuntimeFailure(ex))", model)
        self.assertIn("return null;", model)
        self.assert_ordered(
            member("ExternalLogPipeline", "ClassifyPanel"),
            "catch (Exception error)",
            "return Task.FromResult(line);",
        )

    def assert_final_queue_capture_clearance(self):
        drain = member("TaskLogPanel", "Drain")
        cleanup = ("if (final) { output.CanCaptureError = false; "
                   "output.ErrorCaptureId = string.Empty; }")
        self.assert_ordered(
            drain,
            "var output = status == TaskStatus.RanToCompletion ? item.Output.Result : item.Original;",
            "if (output.AnalysisModelIdentity.Length != 0 &&",
            "output = item.Original;",
            "if (output.ModelOnly)",
            "output.DisplayOverride = item.Original.DisplayOverride;",
            cleanup,
            "emit(item.Value, output);",
        )
        self.assertEqual(drain.count("output.CanCaptureError = false"), 1)
        self.assertEqual(drain.count("output.ErrorCaptureId = string.Empty"), 1)

        read = member("ExternalLogTail", "Read")
        self.assert_ordered(
            read,
            "if (final) { RawErrorCaptureId = string.Empty; }",
            "_panelQueue.Drain((_, line) => result.Add(line), final);",
        )
        self.assertNotIn("line.CanCaptureError = false", read)
        self.assertNotIn("line.ErrorCaptureId = string.Empty", read)

    def test_logchecks_fixture_label_type_and_variable_pong_contract(self):
        # The queue's generic value is the caller's label, not its log row.
        production = source("TaskLogPanel")
        self.assertIn("public void Add(T value, ExternalLogLine original, Task<ExternalLogLine> output", production)
        fixture = (Path(__file__).resolve().parent / "Yomori.LogChecks/Program.cs").read_text(encoding="utf-8-sig")
        for name in ("queue", "staleQueue", "failedQueue", "analyzePanel"):
            self.assertIn(f"var {name} = new TaskLogQueue<string>();", fixture)
        self.assertNotIn("new TaskLogQueue<ExternalLogLine>();", fixture)
        # A variable token is a runtime equality, not a C# constant property pattern.
        self.assertIn("is PingFrame { Type: AgentMessageTypes.Pong } pong && pong.T == ping", fixture)
        self.assertNotIn("T: ping }", fixture)

    def test_final_queue_drain_clears_fallback_and_completed_model_capture_state(self):
        self.assert_final_queue_capture_clearance()

    def test_final_queue_clearance_mutations_are_rejected(self):
        cleanup = ("if (final) { output.CanCaptureError = false; "
                   "output.ErrorCaptureId = string.Empty; }")

        def reject(old: str, new: str) -> None:
            real_member = member
            drain = real_member("TaskLogPanel", "Drain")
            self.assertEqual(drain.count(old), 1, old)
            changed = drain.replace(old, new)
            self.assertNotEqual(drain, changed)

            def changed_member(file: str, name: str) -> str:
                if file == "TaskLogPanel" and name == "Drain":
                    return changed
                return real_member(file, name)

            with patch.object(sys.modules[__name__], "member", changed_member):
                with self.assertRaises(AssertionError):
                    self.assert_final_queue_capture_clearance()

        with self.subTest(mutation="only-clear-original"):
            reject(cleanup, "if (final && ReferenceEquals(output, item.Original)) { "
                            "output.CanCaptureError = false; output.ErrorCaptureId = string.Empty; }")
        with self.subTest(mutation="keep-error-capture-id"):
            reject(cleanup, "if (final) { output.CanCaptureError = false; }")
        with self.subTest(mutation="keep-can-capture-error"):
            reject(cleanup, "if (final) { output.ErrorCaptureId = string.Empty; }")
        with self.subTest(mutation="clear-normal-stage-rows"):
            reject(cleanup, "if (final || true) { output.CanCaptureError = false; "
                            "output.ErrorCaptureId = string.Empty; }")

    def test_detail_cache_hit_skips_inference_and_incomplete_results_are_not_saved(self):
        lookup = member(DETAIL, "ReadTimelineLogAnalysis")
        self.assertNotIn("TaskLogModel.Acquire", lookup)
        self.assert_ordered(lookup, "TaskLogModel.Identity", "LogAnalysisIdentity.For(model)",
                            "Version = identity.StructureVersion, Identity = identity.Key",
                            "taskName, log.ScriptPath, log.Original", "File.ReadAllText(path)")
        self.assert_ordered(member("Views/StatsPage.xaml", "ShowTimelineErrorAsync"), "ReadTimelineLogAnalysis(",
                            "needsAnalysis = analysis is { Projection: null }", "if (needsAnalysis && analysis is not null)",
                            "dialog.Opened +=", "projectionLifetime.Cancel()", "await projectionTask")
        self.assert_ordered(member(DETAIL, "FormatTimelineErrorLogAsync"), "using var usage = TaskLogModel.Acquire()",
                            "analysis.Model != session.Identity", "if (label is null) completed = false;",
                            "cancellation.ThrowIfCancellationRequested()", "ready is false || !ReferenceEquals(usage.ActiveSession, session)",
                            "if (completed && analysis.Identity == LogAnalysisIdentity.For(session.Identity).Key",
                            "analysis.LabelIdentity == LogAnalysisIdentity.LabelIdentity(log.ScriptPath)",
                            "SaveTimelineLogAnalysis(analysis.CachePath, projection)")

    def assert_identity_check(self) -> None:
        identity = source("LogAnalysisIdentity")
        findings = source("TaskLogFindings")
        detail = source(DETAIL)

        header = re.search(r"internal sealed record LogAnalysisIdentity\((.*?)\)", identity, re.S)
        self.assertIsNotNone(header)
        for field in ("int StructureVersion", "string AdapterRuleRevision", "string ParseRuleRevision",
                      "string RenderRuleRevision", "string ModelIdentity"):
            self.assertIn(field, header[1])
        key = re.search(r"internal string Key =>(.*?);", identity, re.S)
        self.assertIsNotNone(key)
        for field in ("StructureVersion", "AdapterRuleRevision", "ParseRuleRevision",
                      "RenderRuleRevision", "ModelIdentity"):
            self.assertIn(field, key[1])
        self.assert_ordered(identity, "CurrentStructureVersion", "BuildIdentity, BuildIdentity, BuildIdentity",
                            "ModelIdentity")
        self.assertIn("AssemblyInformationalVersionAttribute", identity)
        self.assertIn("if (HasSourceRevision(informational)) return informational!.Trim();", identity)
        self.assertNotIn("GetName().Version", identity)
        self.assertIn('"unknown-build-" + Guid.NewGuid().ToString("N")', identity)
        for token in ("interface.json", '"tasks"', '"locales"', "zh_cn.json", '"resource"',
                      '"pipeline"', "File.ReadAllBytes"):
            self.assertIn(token, identity)
        self.assertNotIn("LexVersion", identity)
        self.assertIn("RulesFor(string modelIdentity) => LogAnalysisIdentity.For(modelIdentity).Key", findings)
        self.assertIn("Rules => RulesFor(TaskLogModel.Identity)", findings)
        self.assertIn("string? Model = null, string? Identity = null", findings)
        self.assert_ordered(member("TaskLogFindings", "Append"),
                            "new LiveRow(offset, offset + bytes.Length, analyzed, RowSignature(row)",
                            "LogAnalysisIdentity.For(model).Key")
        scan = member("TaskLogFindings", "ReadScan")
        self.assert_ordered(scan, "Rules: not null", "scan.Creation == creation && scan.Offset <= length",
                            "scan.Rules == Rules", "scan.Anchor == Anchor(path, scan.Offset)", "return new Scan(creation, 0,")
        self.assert_ordered(member("TaskLogFindings", "SaveScan"), "scan.Rules != Rules", "File.Move(")
        live = member("TaskLogFindings", "ReadLive")
        self.assert_ordered(live, "var expectedIdentity = model is null ? null : LogAnalysisIdentity.For(model).Key;",
                            "entry.Model != model",
                            "string.Equals(entry.Identity, expectedIdentity, StringComparison.Ordinal)",
                            "Complete = false", "Errors = Array.Empty<Finding>()")
        self.assertNotIn("error.CaptureId.Length > 0", live)
        lookup = member(DETAIL, "ReadTimelineLogAnalysis")
        self.assert_ordered(lookup, "LogAnalysisIdentity.For(model)",
                            "var labelIdentity = LogAnalysisIdentity.LabelIdentity(log.ScriptPath)",
                            "Version = identity.StructureVersion, Identity = identity.Key, LabelIdentity = labelIdentity",
                            "taskName, log.ScriptPath, log.Original",
                            "new TimelineLogAnalysis(path, projection, model, identity.Key, labelIdentity)")
        fmt = member(DETAIL, "FormatTimelineErrorLogAsync")
        self.assert_ordered(fmt, "analysis.Model != session.Identity",
                            "analysis.Identity != LogAnalysisIdentity.For(session.Identity).Key",
                            "if (completed && analysis.Identity == LogAnalysisIdentity.For(session.Identity).Key",
                            "analysis.LabelIdentity == LogAnalysisIdentity.LabelIdentity(log.ScriptPath)",
                            "SaveTimelineLogAnalysis(analysis.CachePath, projection)")
        self.assertIn("TaskLogFindings.RulesFor(session.Identity)", source("TaskLogArchiveReplay"))
        self.assertIn("recorded.Identity == expectedIdentity", source("TaskLogArchiveReplay"))

    def test_log_analysis_identity_is_linked_in_real_default_check_projects(self):
        tests = Path(__file__).resolve().parent
        required = (APP / "Services/TaskLogFindings.cs", APP / "Services/LogAnalysisIdentity.cs",
                    APP / "Services/FailureLog.cs", APP / "Models/LogLabelMap.cs")
        for name in ("RunnerMemoryChecks", "Yomori.LogChecks"):
            project = tests / name / f"{name}.csproj"
            tree = ET.parse(project)
            self.assertEqual(tree.findtext(".//EnableDefaultCompileItems"), "false")
            included = [(project.parent / path.replace("\\", "/")).resolve()
                        for item in tree.iter("Compile")
                        for path in item.attrib.get("Include", "").split(";") if path]
            for source_path in required:
                self.assertEqual(included.count(source_path.resolve()), 1, (name, source_path.name))

    def test_log_analysis_identity_wires_scan_live_and_history_caches(self):
        self.assert_identity_check()

    def test_identity_guard_mutations_are_rejected(self):
        mutations = [
            ("LogAnalysisIdentity", "        StructureVersion,\n", "",
             "key-structure-field"),
            ("LogAnalysisIdentity", "BuildIdentity, BuildIdentity, BuildIdentity", "BuildIdentity",
             "rule-revision-stages"),
            ("LogAnalysisIdentity", '"unknown-build-" + Guid.NewGuid().ToString("N")', '"unknown-build"',
             "nonce-fallback"),
            ("LogAnalysisIdentity", "if (HasSourceRevision(informational)) return informational!.Trim();",
             "if (!string.IsNullOrWhiteSpace(informational)) return informational.Trim();", "weak-build-accepted"),
            ("LogAnalysisIdentity", "File.ReadAllBytes(file)", "Array.Empty<byte>()", "labels-drop-content"),
            ("TaskLogFindings", "LogAnalysisIdentity.For(modelIdentity).Key", '$"1-{modelIdentity}"',
             "legacy-rules-format"),
            ("TaskLogFindings", "LogAnalysisIdentity.For(model).Key);", "null);",
             "append-drops-identity"),
            ("TaskLogFindings", ", Rules: not null", "", "read-scan-missing-rules"),
            ("TaskLogFindings", " && scan.Rules == Rules", "", "read-scan-drops-rules"),
            ("TaskLogFindings", "if (scan.Anchor == Anchor(path, scan.Offset)) return scan;", "return scan;",
             "read-scan-drops-anchor"),
            ("TaskLogFindings", "if (string.IsNullOrEmpty(scan.Rules) || scan.Rules != Rules)",
             "if (string.IsNullOrEmpty(scan.Rules))", "save-scan-drops-identity"),
            ("TaskLogFindings", "!string.Equals(entry.Identity, expectedIdentity, StringComparison.Ordinal)",
             "false", "read-live-drops-identity"),
            ("TaskLogFindings", "entry.Model != model ||", "", "read-live-drops-model"),
            ("TaskLogFindings", "Complete = false, Errors = Array.Empty<Finding>()",
             "Complete = false, Errors = entry.Errors.Where(error => error.CaptureId.Length > 0).ToArray()",
             "read-live-keeps-stale-errors"),
            ("TaskLogArchiveReplay", "recorded.Identity == expectedIdentity &&", "", "replay-drops-live-identity"),
            (DETAIL, "Version = identity.StructureVersion, Identity = identity.Key, LabelIdentity = labelIdentity",
             "Version = identity.StructureVersion, LabelIdentity = labelIdentity", "history-drops-identity"),
            (DETAIL, "LabelIdentity = labelIdentity,", "", "history-drops-label-identity"),
            (DETAIL, "if (analysis.Identity != LogAnalysisIdentity.For(session.Identity).Key) return null;",
             "if (false) return null;", "format-drops-identity"),
            (DETAIL, "analysis.LabelIdentity == LogAnalysisIdentity.LabelIdentity(log.ScriptPath))",
             "true)", "format-drops-label-identity"),
        ]
        for file, old, new, label in mutations:
            with self.subTest(mutation=label):
                originals = {name: source(name) for name in
                             ("LogAnalysisIdentity", "TaskLogFindings", "TaskLogArchiveReplay", DETAIL)}
                changed = originals[file].replace(old, new, 1)
                self.assertNotEqual(originals[file], changed, old)

                def changed_source(name: str) -> str:
                    return changed if name == file else originals[name]

                with patch.object(sys.modules[__name__], "source", changed_source):
                    with self.assertRaises(AssertionError):
                        self.assert_identity_check()

    def test_cache_identity_counterexamples_reject_every_drift(self):
        base = _CacheIdentity(2, "2.4.1-dev.42+abc1234", "2.4.1-dev.42+abc1234",
                              "2.4.1-dev.42+abc1234", "vulkan-int8-aa-input2")
        anchor = "A" * 64
        scan = {"rules": base.key(), "anchor": anchor}
        live = {"model": base.model, "identity": base.key(), "complete": True}
        self.assertEqual(base.key(), '{"StructureVersion":2,"AdapterRuleRevision":"2.4.1-dev.42+abc1234",'
                                     '"ParseRuleRevision":"2.4.1-dev.42+abc1234",'
                                     '"RenderRuleRevision":"2.4.1-dev.42+abc1234",'
                                     '"ModelIdentity":"vulkan-int8-aa-input2"}')
        self.assertTrue(_scan_hit(scan, base, anchor))
        self.assertTrue(_live_hit(live, base))

        variants = {
            "structure": replace(base, structure=base.structure + 1),
            "adapter": replace(base, adapter=base.adapter + "-change"),
            "parse": replace(base, parse=base.parse + "-change"),
            "render": replace(base, render=base.render + "-change"),
            "model": replace(base, model="minimind-other-input2"),
        }
        for name, changed in variants.items():
            with self.subTest(field=name):
                self.assertNotEqual(base.key(), changed.key())
                self.assertFalse(_scan_hit(scan, changed, anchor))
                self.assertFalse(_live_hit(live, changed))
                self.assertFalse(_scan_hit({"rules": changed.key(), "anchor": anchor}, base, anchor))
                self.assertFalse(_live_hit({"model": changed.model, "identity": changed.key()}, base))

        for name, old_scan in {
            "missing-rules": {"anchor": anchor},
            "null-rules": {"rules": None, "anchor": anchor},
            "legacy-rules": {"rules": f"1-{base.model}", "anchor": anchor},
        }.items():
            with self.subTest(old_scan=name):
                self.assertFalse(_scan_hit(old_scan, base, anchor))
        for name, old_live in {
            "missing-identity": {"model": base.model, "complete": True},
            "null-identity": {"model": base.model, "identity": None, "complete": True},
            "missing-model": {"identity": base.key(), "complete": True},
            "model-only": {"model": base.model, "complete": True},
        }.items():
            with self.subTest(old_live=name):
                self.assertFalse(_live_hit(old_live, base))

        with self.subTest(case="model-change"):
            self.assertFalse(_scan_hit(scan, replace(base, model="other-model"), anchor))
            self.assertFalse(_live_hit(live, replace(base, model="other-model")))
        with self.subTest(case="anchor-change"):
            self.assertFalse(_scan_hit(scan, base, "B" * 64))
            self.assertTrue(_scan_hit(scan, base, anchor))

    def test_stale_live_identity_errors_cannot_shadow_rebuilt_scan_findings(self):
        live = member("TaskLogFindings", "ReadLive")
        self.assertIn("Complete = false, Errors = Array.Empty<Finding>()", live)
        self.assertNotIn("error.CaptureId.Length > 0", live)

        old = {"offset": 40, "index": 0, "error": "旧模型结论", "capture": "old-capture"}
        rebuilt = {"offset": 40, "index": 0, "error": "当前规则结论", "capture": ""}
        stale = {"offset": 40, "complete": False, "identity_matches": False, "errors": [old]}
        legacy = _project_live_findings([stale], [rebuilt])
        self.assertEqual(legacy, ["旧模型结论"],
                         "counterexample must show a retained stale finding shadows the rebuilt one")

        def fixed_row(row: dict) -> dict:
            if row["identity_matches"]:
                return row
            return {**row, "complete": False, "errors": []}

        self.assertEqual(_project_live_findings([fixed_row(stale)], [rebuilt]), ["当前规则结论"])

    def test_build_identity_requires_proven_source_revision(self):
        strong = "2.4.1-dev.42+abc1234"
        for value in (None, "", "2.4.1", "2.4.1.0", "2.4.1-dev.local", "2.4.1+20261228"):
            with self.subTest(weak=value):
                self.assertFalse(_has_source_revision(value))
                self.assertNotEqual(_build_identity(value, "process-a"), _build_identity(value, "process-b"))
        self.assertTrue(_has_source_revision(strong))
        self.assertTrue(_has_source_revision("2.4.1+0123456789abcdef0123456789abcdef01234567"))
        self.assertEqual(_build_identity(strong, "process-a"), _build_identity(strong, "process-b"))
        self.assertEqual(_build_identity(strong, "process-a"), strong)

    def test_history_excerpt_cache_identity_tracks_label_mapping_content(self):
        lookup = member(DETAIL, "ReadTimelineLogAnalysis")
        self.assert_ordered(lookup, "LogAnalysisIdentity.LabelIdentity(log.ScriptPath)",
                            "LabelIdentity = labelIdentity", "taskName, log.ScriptPath, log.Original")
        identity = source("LogAnalysisIdentity")
        for token in ("interface.json", '"tasks"', '"locales"', "zh_cn.json", '"resource"',
                      '"pipeline"', "File.ReadAllBytes"):
            self.assertIn(token, identity)

        base = {
            "interface.json": b'{"import":["tasks/a.json"]}',
            "tasks/a.json": '{"entry":"A","label":"旧任务"}'.encode(),
            "locales/zh_cn.json": '{"$task":"旧词条"}'.encode(),
            "resource/pipeline/nodes.json": '{"A":{"desc":"旧节点"}}'.encode(),
        }
        original = _label_mapping_key(base)
        self.assertEqual(_label_mapping_key(dict(base)), original)
        for path, content in {
            "interface.json": b'{"import":["tasks/b.json"]}',
            "tasks/a.json": '{"entry":"A","label":"新任务"}'.encode(),
            "locales/zh_cn.json": '{"$task":"新词条"}'.encode(),
            "resource/pipeline/nodes.json": '{"A":{"desc":"新节点"}}'.encode(),
        }.items():
            with self.subTest(changed=path):
                changed = dict(base)
                changed[path] = content
                self.assertNotEqual(_label_mapping_key(changed), original)

    def test_history_excerpt_cache_write_stays_atomic_and_bounded(self):
        write = member(DETAIL, "SaveTimelineLogAnalysis")
        self.assert_ordered(
            write,
            "const int maxCachedExcerpts = 64",
            "var temporary = path +",
            "File.WriteAllText(temporary, projection)",
            "File.Move(temporary, path, overwrite: true)",
            ".OrderByDescending(file => file.LastWriteTimeUtc).Skip(maxCachedExcerpts)",
            "old.Delete()",
            "File.Delete(temporary)",
        )

    def test_history_replay_reuses_matching_rows_and_retries_an_incomplete_row(self):
        self.assert_ordered(member("Views/StatsPage.LogAnalysis", "RefreshTimelineFindings"),
                            "TaskLogArchiveReplay.Load(", "if (archives.Length == 0 || !pending)", "return;",
                            "TaskLogArchiveReplay.ReplayAsync(")
        self.assert_ordered(member("TaskLogFindings", "ReadScan"), "scan.Creation == creation && scan.Offset <= length",
                            "scan.Rules == Rules", "scan.Anchor == Anchor(path, scan.Offset)", "return new Scan(creation, 0,")
        self.assert_ordered(member("TaskLogArchiveReplay", "ReplayAsync"), "using var usage = TaskLogModel.Acquire()",
                            "archives.Where(item => item.Pending)", "await ReplayArchiveAsync(", "!ReferenceEquals(usage.ActiveSession, session)")
        replay = member("TaskLogArchiveReplay", "ReplayArchiveAsync")
        self.assert_ordered(replay, "await AnalyzeAsync(entry, replayContext: false)", "if (analyzed is null)",
                            "return false;", "offset = position;", "finally", "Save();", "Offset = offset")
        self.assert_ordered(replay, "live.TryGetValue(entry.Offset,", "recorded.Complete && recorded.Model == session.Identity",
                            "recorded.End == entry.End && recorded.Signature == entry.Signature",
                            "if (!result.AnalysisComplete) return null;")

    def test_completion_and_notifications_consume_execution_events(self):
        self.assert_ordered(member("RdpChannelSession", "Tick"), "if (ev.Kind == RdpEventKinds.ExternalLog)",
                            "continue;", "tick.NewEvents.Add(ev)", "if (ev.Kind == RdpEventKinds.Finished)", "tick.SawFinished = true")
        self.assert_ordered(member(HOST, "ApplyChannelTick"), "foreach (var ev in tick.NewEvents)",
                            "ev.Kind == RdpEventKinds.TaskDone && RdpSettings.NotifyOnTaskDone", "NotificationService.Show(")
        self.assertIn("IsAbnormal = info.IsAbnormal", member(HOST, "OnRunnerTaskCompleted"))
        for name in ("OnRunnerTaskCompleted", "OnRunnerFinished", "ApplyChannelTick", "ReportSessionCompletion", "FinishRunPart"):
            with self.subTest(name=name):
                if name == 'FinishRunPart':
                    self.assertIn('Runs.Complete(session, result, correlation, publish)', source(HOST))
                    body = member('Application/Runs/RunSessionOwner', 'Complete')
                else:
                    body = member(HOST, name)
                self.assertNotRegex(body, r"TaskLogModel|AnalysisErrors|ModelBoundary|ExternalLogKind|PanelKind")

    def test_model_and_history_services_have_no_direct_control_side_effects(self):
        # Live entry points still own the actual capture call, but model and history
        # outputs must never enable or request it.
        forbidden = re.compile(
            r"\b(?:RequestLogErrorScreenshot|TryCaptureModelLogError|SendLogErrorCapture|"
            r"CaptureTaskScreenshot|RaiseTaskCompleted|FinishRunPart|TryComplete|TryFinalize)\s*\("
            r"|\bNotificationService\."
        )
        for file in ("ExternalLogPipeline", "TaskLogModel", "TaskLogPanel", "TaskLogArchiveReplay", "TaskLogFindings", DETAIL):
            with self.subTest(file=file):
                self.assertEqual(forbidden.findall(source(file)), [])


if __name__ == "__main__":
    unittest.main()
