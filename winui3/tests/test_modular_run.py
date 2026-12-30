"""Offline P5 production wiring checks. Runner behavior requires GitHub Actions."""

from collections import Counter
from pathlib import Path
import re
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

if __package__:
    from ._csharp_checks import assertion_condition, default_tests, method, read_csharp as source, statements
else:
    from _csharp_checks import assertion_condition, default_tests, method, read_csharp as source, statements


WINUI = Path(__file__).resolve().parents[1]
CORE = WINUI / "src/Yomori.Core/Domain/Runs"
APP = WINUI / "src/Yomori.App"
VM = APP / "ViewModels"
RUNNER = WINUI / "tests/RunnerMemoryChecks"
CONTRACTS = ("RunCommandRequest", "RunPlanSnapshot", "RunFact", "RunOutcome")
STATE_FILES = ("RunDirective", "RunEvent", "RunTransition", "RunStateMachine")


def project_paths(tree, tag):
    return Counter(path.resolve() for item in tree.iter(tag)
                   for pattern in item.attrib["Include"].replace("\\", "/").split(";")
                   for path in RUNNER.glob(pattern))


def _matching_delimiter(text, start, opener, closer):
    depth = 0
    for index in range(start, len(text)):
        if text[index] == opener:
            depth += 1
        elif text[index] == closer:
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError(f"Unclosed {opener}")


def _member_body(code, name, *, constructor=False):
    if constructor:
        pattern = rf"^    public {re.escape(name)}\s*\("
    else:
        pattern = rf"^    (?:public|private|internal)\s+[^\n(]*?\b{re.escape(name)}\s*\("
    match = re.search(pattern, code, re.M)
    if not match:
        raise AssertionError(f"Missing member declaration for {name}")
    open_paren = code.index("(", match.start())
    close_paren = _matching_delimiter(code, open_paren, "(", ")")
    brace = code.find("{", close_paren)
    semicolon = code.find(";", close_paren)
    if brace < 0 or (semicolon >= 0 and semicolon < brace):
        raise AssertionError(f"Member {name} is not block-bodied")
    close_brace = _matching_delimiter(code, brace, "{", "}")
    return code[brace + 1:close_brace]


def _member_text(code, name):
    pattern = rf"^    (?:public|private|internal)\s+[^\n(]*?\b{re.escape(name)}\s*\("
    match = re.search(pattern, code, re.M)
    if not match:
        raise AssertionError(f"Missing member declaration for {name}")
    open_paren = code.index("(", match.start())
    close_paren = _matching_delimiter(code, open_paren, "(", ")")
    cursor = close_paren + 1
    while cursor < len(code) and code[cursor].isspace():
        cursor += 1
    if code[cursor] == "{":
        end = _matching_delimiter(code, cursor, "{", "}") + 1
    else:
        end = code.find(";", cursor) + 1
    return code[match.start():end]


def _statement_end(text, start):
    paren = bracket = brace = 0
    for index in range(start, len(text)):
        char = text[index]
        if char == "(":
            paren += 1
        elif char == ")":
            paren -= 1
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket -= 1
        elif char == "{":
            brace += 1
        elif char == "}":
            if brace == 0 and paren == 0 and bracket == 0:
                return index
            brace -= 1
        elif char == ";" and paren == 0 and bracket == 0 and brace == 0:
            return index + 1
    return len(text)


def _if_blocks(body):
    blocks = []
    for match in re.finditer(r"\bif\s*\(", body):
        open_paren = body.index("(", match.start())
        close_paren = _matching_delimiter(body, open_paren, "(", ")")
        condition = body[open_paren + 1:close_paren]
        cursor = close_paren + 1
        while cursor < len(body) and body[cursor].isspace():
            cursor += 1
        if cursor < len(body) and body[cursor] == "{":
            close_brace = _matching_delimiter(body, cursor, "{", "}")
            consequent = body[cursor + 1:close_brace]
            end = close_brace + 1
        else:
            end = _statement_end(body, cursor)
            consequent = body[cursor:end]
        else_body = ""
        tail = end
        while tail < len(body) and body[tail].isspace():
            tail += 1
        if body.startswith("else", tail) and (tail + 4 == len(body) or not body[tail + 4].isalnum()):
            else_cursor = tail + 4
            while else_cursor < len(body) and body[else_cursor].isspace():
                else_cursor += 1
            if else_cursor < len(body) and body[else_cursor] == "{":
                close_else = _matching_delimiter(body, else_cursor, "{", "}")
                else_body = body[else_cursor + 1:close_else]
            else:
                else_body = body[else_cursor:_statement_end(body, else_cursor)]
        blocks.append({
            "cond": condition,
            "cons": consequent,
            "else": else_body,
            "start": match.start(),
            "end": end,
        })
    return blocks


def _strip_outer_parens(expression):
    expression = expression.strip()
    while expression.startswith("("):
        close = _matching_delimiter(expression, 0, "(", ")")
        if close != len(expression) - 1:
            break
        expression = expression[1:close].strip()
    return expression


def _split_top_level(text, separator):
    parts = []
    start = 0
    paren = bracket = brace = 0
    index = 0
    while index < len(text):
        char = text[index]
        if char == "(":
            paren += 1
        elif char == ")":
            paren -= 1
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket -= 1
        elif char == "{":
            brace += 1
        elif char == "}":
            brace -= 1
        if paren == 0 and bracket == 0 and brace == 0 and text.startswith(separator, index):
            parts.append(text[start:index])
            index += len(separator)
            start = index
            continue
        index += 1
    parts.append(text[start:])
    return parts


def _literal_truth(expression):
    expression = _strip_outer_parens(expression)
    if expression in ("true", "false"):
        return expression == "true"
    if expression.startswith("!"):
        inner = _literal_truth(expression[1:])
        return None if inner is None else not inner
    return None


def _condition_enabled(condition):
    if _literal_truth(condition) is False:
        return False
    for operand in _split_top_level(condition, "&&"):
        if _literal_truth(operand) is False:
            return False
    return True


def _assignments(body):
    result = {}
    for match in re.finditer(
            r"(?<![\w.=!<>])(?:var\s+)?([A-Za-z_]\w*)\s*=(?!=)\s*([^;]+);", body):
        result[match[1]] = match[2].strip()
    return result


def _expand_condition(condition, assignments, seen=None):
    seen = set() if seen is None else set(seen)
    expanded = condition
    for name in set(re.findall(r"\b[A-Za-z_]\w*\b", condition)):
        if name in seen or name not in assignments:
            continue
        seen.add(name)
        expanded += " (" + _expand_condition(assignments[name], assignments, seen) + ")"
    return expanded


def _guard_blocks(body, predicate):
    assignments = _assignments(body)
    result = []
    for block in _if_blocks(body):
        if not _condition_enabled(block["cond"]):
            continue
        expanded = _expand_condition(block["cond"], assignments)
        if predicate(expanded, block):
            result.append({**block, "expanded": expanded})
    return result


def _call_arguments(text, name):
    result = []
    for match in re.finditer(rf"\b{re.escape(name)}\s*\(", text):
        open_paren = text.index("(", match.start())
        close_paren = _matching_delimiter(text, open_paren, "(", ")")
        result.append([part.strip() for part in
                       _split_top_level(text[open_paren + 1:close_paren], ",")])
    return result


def _resolve_expression(expression, body, seen=None):
    seen = set() if seen is None else set(seen)
    expression = _strip_outer_parens(expression)
    if re.fullmatch(r"[A-Za-z_]\w*", expression) and expression not in seen:
        assignments = _assignments(body)
        if expression in assignments:
            seen.add(expression)
            return _resolve_expression(assignments[expression], body, seen)
    return expression


def _is_readonly_copy(expression, body, parameter, seen=None):
    seen = set() if seen is None else set(seen)
    expression = _strip_outer_parens(expression)
    match = re.fullmatch(r"(?:System\.)?Array\.AsReadOnly\s*\((.*)\)", expression, re.S)
    if match:
        return _is_independent_copy(match[1], body, parameter, seen)
    match = re.fullmatch(
        r"new\s+(?:System\.Collections\.ObjectModel\.)?ReadOnlyCollection\s*<[^>]+>\s*\((.*)\)",
        expression, re.S)
    if match:
        return _is_independent_copy(match[1], body, parameter, seen)
    match = re.fullmatch(r"(.+)\.AsReadOnly\s*\(\s*\)", expression, re.S)
    if match:
        return _is_independent_copy(match[1], body, parameter, seen)
    return False


def _is_independent_copy(expression, body, parameter, seen=None):
    seen = set() if seen is None else set(seen)
    expression = _strip_outer_parens(expression)
    if re.fullmatch(r"[A-Za-z_]\w*", expression):
        if expression == parameter:
            return False
        if expression not in seen:
            assignment = _assignments(body).get(expression)
            if assignment is not None:
                seen.add(expression)
                return _is_independent_copy(assignment, body, parameter, seen)
        return False
    if re.search(rf"\(\s*[^()]*\)\s*{re.escape(parameter)}\b", expression):
        return False
    if re.search(rf"\b{re.escape(parameter)}\b\s*(?:\?\?|as\b)", expression):
        return False
    if re.search(r"\.(?:ToArray|ToList)\s*\(", expression):
        return True
    if re.search(rf"\bnew\s+(?:List|HashSet)\s*<[^>]+>\s*\(\s*{re.escape(parameter)}\b",
                 expression):
        return True
    if re.search(r"\bnew\s+[A-Za-z_][\w.<>?]*\s*\[", expression):
        return True
    return False


class RunCoordinatorChecks(unittest.TestCase):
    owner = source(APP / 'Application/Runs/RunSessionOwner.cs')
    effects = source(VM / 'MainViewModel.RunEffects.cs')
    @classmethod
    def setUpClass(cls):
        cls.vm = source(VM / "MainViewModel.cs")
        cls.service = source(APP / "Services/RunCoordinator.cs")
        cls.facade, cls.adapter = cls.service.split("internal sealed class RunCoordinatorObserver", 1)
        cls.coordinator = source(CORE / "RunHostStateMachine.cs")
        cls.batch = source(APP / "Services/RunBatch.cs")

    def _assert_history_entry_is_read_only(self):
        transition = source(CORE / "RunTransition.cs", keep_literals=False)
        start = transition.index("public sealed record RunHistoryEntry")
        end = transition.index("public sealed record RunSessionState", start)
        history = transition[start:end]
        self.assertIn("public sealed record RunHistoryEntry", history)
        self.assertNotRegex(
            history,
            r"public\s+sealed\s+record\s+RunHistoryEntry\s*\(",
            "RunHistoryEntry must not use a positional record constructor that synthesizes public init accessors.")
        self.assertNotRegex(history, r"\b(?:set|init)\s*;",
                            "RunHistoryEntry must not expose mutable properties.")
        for prop_type, prop in (
                ("RunHistoryKind", "Kind"),
                ("string", "BatchId"),
                ("string", "Source"),
                ("string?", "SessionId"),
                ("string?", "ChannelId"),
                ("string?", "CommandId"),
                ("DispatchExecutionResult?", "Result"),
                ("string?", "FailureStage")):
            self.assertRegex(
                history,
                rf"public\s+{re.escape(prop_type)}\s+{prop}\s*\{{\s*get\s*;\s*\}}",
                f"RunHistoryEntry.{prop} must be get-only.")
        self.assertIn("if (string.IsNullOrWhiteSpace(batchId))", history)
        self.assertIn("if (string.IsNullOrWhiteSpace(source))", history)
        self.assertIn("throw new ArgumentException", history)

    def test_core_contracts_are_read_only_and_share_real_dispatch_types(self):
        for name in CONTRACTS:
            code = source(CORE / f"{name}.cs")
            self.assertIn("namespace Yomori.Domain.Runs;", code)
            self.assertIn(f"public sealed record {name}", code)
            self.assertNotRegex(code, r"\b(?:set|init)\s*;|Yomori\.(?:Services|Models)|Microsoft\.UI")
            for field in ("BatchId",) if name == "RunPlanSnapshot" else ("BatchId", "ChannelId", "SessionId", "CommandId"):
                self.assertRegex(code, rf"public string\?? {field} (?:\{{ get; \}}|=>)")
        plan = source(CORE / "RunPlanSnapshot.cs")
        self.assertIn("commands.ToArray()", plan)
        self.assertIn("new ReadOnlyCollection<RunCommandRequest>(copy)", plan)
        self.assertIn("copy.Length == 0", plan)
        self.assertIn("command.BatchId, BatchId", plan)
        self.assertIn("Distinct(StringComparer.Ordinal).Count() != copy.Length", plan)
        domain = source(CORE / "DispatchAttempt.cs")
        for name in ("DispatchAttemptState", "DispatchAttemptFact", "DispatchDecision"):
            self.assertIn(f"record {name}(", domain)
        consumers = self.service + self.vm + source(RUNNER / "RunCoordinatorChecks.cs")
        for name in ("DispatchFactKind", "DispatchExecutionResult", "DispatchDeliveryEvidence", "DispatchIgnoreReason"):
            enum = re.search(rf"public enum {name}\s*\{{([^}}]+)\}}", domain).group(1)
            used = set(re.findall(rf"\b{name}\.(\w+)", consumers))
            self.assertTrue(used)
            self.assertFalse(used - set(re.findall(r"\b(\w+)\s*,", enum)), name)
        self._assert_history_entry_is_read_only()

    def test_authoritative_run_state_machine_is_pure_core_only(self):
        state = {name: source(CORE / f"{name}.cs", keep_literals=False) for name in STATE_FILES}
        joined = "\n".join(state.values())
        for name, code in state.items():
            self.assertIn("namespace Yomori.Domain.Runs;", code, name)
        for forbidden in ("Yomori.App", "Yomori.Services", "Yomori.Models", "Microsoft.UI",
                          "IRdpChannelGateway", "RdpChannelSession", "ScriptRunner",
                          "NotificationService", "System.IO", "System.Diagnostics",
                          "System.Threading.Tasks", "File.", "Directory.", "Process."):
            self.assertNotIn(forbidden, joined)
        for contract in CONTRACTS:
            self.assertRegex(joined, rf"\b{contract}\b")

        directive = state["RunDirective"]
        self.assertIn("public sealed record RunDirective", directive)
        self.assertNotRegex(directive, r"\b(?:set|init)\s*;")
        for kind in ("PrepareSession", "WriteCommand", "RequestStop", "ResendStop",
                     "RequestCompletionGate", "PublishSessionCompletion",
                     "RequestFinalizationGate", "PublishBatchCompletion", "ReleaseBatch"):
            self.assertIn(kind, directive)

        event = state["RunEvent"]
        self.assertIn("public sealed record RunEvent", event)
        for kind in ("Start", "BindCommand", "SessionPrepared", "ReportFact", "StopRequested",
                     "StopRetryRequested", "RequestCompletion", "CompletionGateAccepted",
                     "CompletionGateRejected", "FinalizationGateAccepted",
                     "FinalizationGateRejected", "ReleaseRequested", "ReleaseAcknowledged"):
            self.assertIn(kind, event)

        transition = state["RunTransition"]
        for stage in ("Preparing", "Running", "Finishing", "Releasing", "Released"):
            self.assertIn(stage, transition)
        for stage in ("Planned", "Ready", "Writing", "Running", "Stopping",
                      "AwaitingCompletion", "CompletionRequested", "Completed", "CompletionRejected"):
            self.assertIn(stage, transition)
        self.assertIn("public static RunMachineState Empty", transition)
        self.assertIn("public IReadOnlyList<RunHistoryEntry> DisplayHistory", transition)
        self.assertIn("public RunDedupeState Dedupe", transition)
        self.assertIn("public IReadOnlyList<string> PublishedCompletionIds", transition)
        self.assertIn("Array.AsReadOnly", transition)
        self.assertNotRegex(transition, r"public\s+(?:List|Dictionary|HashSet)<")
        self.assertIn("public bool IsTerminal", transition)
        self.assertIn("public bool HasStopIntent", transition)

        machine = state["RunStateMachine"]
        self.assertIn("public static class RunStateMachine", machine)
        self.assertIn("public static RunTransition Advance", machine)
        self.assertIn("RetainedHistory = 32", machine)
        self.assertIn("state.Dedupe.ContainsFact", machine)
        self.assertIn("state.Dedupe.ContainsPublishedCompletion", machine)
        self.assertIn("state.Dedupe.ContainsPublishedBatch", machine)
        self.assertIn("StopRetryRequested", machine)
        self.assertIn("RunDirectiveKind.ResendStop", machine)
        self.assertIn("FinalizationGateRejected", machine)
        self.assertIn("CompletionGateRejected", machine)
        self.assertNotRegex(machine, r"\b(?:WriteCommand|WriteStop|TryComplete|TryFinalize|ShowSummary)\s*\(")
        self.assertNotIn("RunStateMachine", self.adapter + self.vm + self.batch)
        admission = method(self.coordinator, "StartObservedBatch")
        self.assertEqual(self.coordinator.count("RunStateMachine.Advance("), 1)
        self.assertIn("RunStateMachine.Advance(RunMachineState.Empty, RunEvent.Start(plan))", admission)
        for check in ("!start.Accepted", "start.Directives.Count != plan.Commands.Count"):
            self.assertLess(admission.index(check), admission.index("RegisterPreparedCommands(batch, plan, start.Directives);"))
        validate = method(self.coordinator, "RegisterPreparedCommands")
        for check in ("directives.Count != plan.Commands.Count", "batch.Id != plan.BatchId",
                      "prepare.Kind != RunDirectiveKind.PrepareSession", "command != plan.Commands[index]",
                      "prepare.BatchId != plan.BatchId", "prepare.SessionId != command.SessionId",
                      "(prepare.ChannelId ?? string.Empty) != command.ChannelId", "prepare.CommandId != command.CommandId"):
            self.assertLess(validate.index(check), validate.index("batch.Register(prepare.Command!);"))
        self.assertIn("throw new InvalidOperationException", validate)
        self.assertIn("RegisterPreparedCommands(_active, plan, RunStateMachine.PrepareHostRegistrations(plan));",
                      method(self.coordinator, "Start"))
        self.assertIn("var directives = PrepareHostRegistrations(plan);", method(machine, "Start"))
        self.assertTrue(admission.endswith("return batch;"))

        fixture = source(RUNNER / "RunCoordinatorChecks.cs")
        for marker in ("CheckRunStateMachine", "RunStateMachine.Advance", "RunIgnoreReason.Cancelled",
                       "RunIgnoreReason.ActiveBatchConflict", "RunIgnoreReason.DuplicateFact",
                       "RunDirectiveKind.WriteCommand", "RunDirectiveKind.ResendStop",
                       "RunDirectiveKind.PublishSessionCompletion", "RunDirectiveKind.PublishBatchCompletion",
                       "RunDirectiveKind.ReleaseBatch", "RunEvent.CompletionGateRejected",
                       "RunEvent.FinalizationGateRejected", "RunSessionStage.Stopping",
                       "RunSessionStage.CompletionRejected", "PublishedCompletionIds",
                       "RetainedHistory"):
            self.assertIn(marker, fixture)

    def test_authoritative_state_machine_enforces_facts_batches_and_immutable_collections(self):
        code = {name: source(CORE / f"{name}.cs", keep_literals=False)
                for name in STATE_FILES}
        transition = code["RunTransition"]
        machine = code["RunStateMachine"]
        plan = source(CORE / "RunPlanSnapshot.cs", keep_literals=False)

        require = _member_body(machine, "RequireCurrentBatch")
        self.assertIn("input.BatchId", require)
        self.assertIn("RunIgnoreReason.StaleBatch", require)
        for handler in ("BindCommand", "SessionPrepared", "ReportFact", "StopRequested",
                        "StopRetryRequested", "RequestCompletion", "CompletionGateAccepted",
                        "CompletionGateRejected", "FinalizationGateAccepted",
                        "FinalizationGateRejected", "ReleaseRequested", "ReleaseAcknowledged"):
            self.assertRegex(_member_body(machine, handler),
                             r"\bRequireCurrentBatch\s*\(", handler)
        for event in ("CompletionGateAccepted", "CompletionGateRejected",
                      "FinalizationGateAccepted", "FinalizationGateRejected",
                      "ReleaseRequested", "ReleaseAcknowledged"):
            text = _member_text(code["RunEvent"], event)
            self.assertRegex(text, r"\bbatchId\s*:", f"{event} must carry BatchId")

        start = _member_body(machine, "Start")
        cancelled_guards = []
        for block in _if_blocks(start):
            if not _condition_enabled(block["cond"]):
                continue
            expanded = _expand_condition(block["cond"], _assignments(start))
            if not re.search(r"\binput\.Cancelled\b", expanded):
                continue
            if re.search(r"!\s*input\.Cancelled\b", expanded):
                continue
            branch = block["cons"] + " " + block["else"]
            if "RunIgnoreReason.Cancelled" in branch and "Ignore(" in branch:
                cancelled_guards.append(block)
        self.assertTrue(cancelled_guards, "Start must keep the active Cancelled guard.")
        cancellation = min(cancelled_guards, key=lambda block: block["start"])
        creation = re.search(r"\bnew\s+RunBatchState\s*\(", start)
        self.assertIsNotNone(creation, "Start must create a batch.")
        self.assertLess(cancellation["start"], creation.start(),
                        "Cancelled must be rejected before creating the batch.")
        self.assertNotRegex(cancellation["cons"],
                            r"\b(?:Accepted|new\s+RunBatchState)\s*\(")

        report = _member_body(machine, "ReportFact")
        fact_guards = _guard_blocks(
            report,
            lambda expanded, block: "ContainsFact(" in expanded and
            "DuplicateFact" in block["cons"] and "Ignore(" in block["cons"])
        self.assertTrue(fact_guards, "ReportFact must keep an effective ContainsFact guard.")
        fact_guard = min(fact_guards, key=lambda block: block["start"])
        attempt_update = re.search(r"\bAttempt\s*=\s*fact\.State\b", report)
        self.assertIsNotNone(attempt_update)
        self.assertLess(fact_guard["start"], attempt_update.start(),
                        "Fact dedupe must run before changing the session attempt.")
        report_accepted = _call_arguments(report, "Accepted")
        self.assertTrue(report_accepted)
        report_dedupe = _resolve_expression(report_accepted[-1][2], report)
        fact_recorded = _call_arguments(report_dedupe, "WithFact")
        self.assertTrue(fact_recorded,
                        "ReportFact success must record the fact through WithFact.")
        self.assertTrue(any("FactKey(" in _resolve_expression(arguments[0], report)
                            for arguments in fact_recorded if arguments),
                        "ReportFact must record the computed fact key.")

        completion_gate = _member_body(machine, "CompletionGateAccepted")
        completion_dedupe = _guard_blocks(
            completion_gate,
            lambda expanded, block: "ContainsPublishedCompletion(" in expanded and
            "DuplicateAction" in block["cons"] and "Ignore(" in block["cons"])
        completion_stage = _guard_blocks(
            completion_gate,
            lambda expanded, block: ("CompletionRequested" in expanded or
                                     "PendingOutcome" in expanded or
                                     "CompletionRejected" in expanded) and
            ("CompletionNotRequested" in block["cons"] or "InvalidStage" in block["cons"]))
        self.assertTrue(completion_dedupe)
        self.assertTrue(completion_stage)
        self.assertLess(min(block["start"] for block in completion_dedupe),
                        min(block["start"] for block in completion_stage),
                        "Completion dedupe must run before the mutable stage guard.")
        completion_accepted = _call_arguments(completion_gate, "Accepted")
        self.assertTrue(completion_accepted)
        published_completion = _call_arguments(
            _resolve_expression(completion_accepted[-1][2], completion_gate),
            "WithPublishedCompletion")
        self.assertTrue(published_completion,
                        "CompletionGateAccepted must record its published completion id.")
        self.assertTrue(any("OperationId(" in
                            _resolve_expression(arguments[0], completion_gate)
                            for arguments in published_completion if arguments))

        completion_reject = _member_body(machine, "CompletionGateRejected")
        self.assertNotIn("PublishSessionCompletion", completion_reject)
        self.assertNotIn("PublishBatchCompletion", completion_reject)
        self.assertNotIn("WithPublishedCompletion", completion_reject)
        self.assertIn("CompletionRejected", completion_reject)
        self.assertRegex(completion_reject,
                         r"\bStage\s*=\s*RunSessionStage\.CompletionRejected\b")
        self.assertTrue(_guard_blocks(
            completion_reject,
            lambda expanded, block: ("CompletionRequested" in expanded or
                                     "PendingOutcome" in expanded) and
            "CompletionNotRequested" in block["cons"]))

        final_gate = _member_body(machine, "FinalizationGateAccepted")
        final_dedupe = _guard_blocks(
            final_gate,
            lambda expanded, block: "ContainsPublishedBatch(" in expanded and
            "DuplicateAction" in block["cons"])
        final_readiness = _guard_blocks(
            final_gate,
            lambda expanded, block: ("FinalizationGateRequested" in expanded or
                                     "RunBatchStage.Finishing" in expanded) and
            "FinalizationNotReady" in block["cons"])
        final_rejected_guard = _guard_blocks(
            final_gate,
            lambda expanded, block: "FinalizationRejected" in expanded and
            "GateAlreadyDecided" in block["cons"])
        self.assertTrue(final_dedupe)
        self.assertTrue(final_readiness)
        self.assertTrue(final_rejected_guard,
                        "FinalizationGateAccepted must keep blocking after rejection.")
        self.assertLess(min(block["start"] for block in final_dedupe),
                        min(block["start"] for block in final_readiness),
                        "Finalization dedupe must run before the mutable stage guard.")
        final_accepted = _call_arguments(final_gate, "Accepted")
        self.assertTrue(final_accepted)
        published_batch = _call_arguments(
            _resolve_expression(final_accepted[-1][2], final_gate),
            "WithPublishedBatch")
        self.assertTrue(published_batch)
        self.assertTrue(any("OperationId(" in
                            _resolve_expression(arguments[0], final_gate)
                            for arguments in published_batch if arguments))

        final_reject = _member_body(machine, "FinalizationGateRejected")
        self.assertNotIn("PublishBatchCompletion", final_reject)
        self.assertNotIn("WithPublishedBatch", final_reject)
        self.assertIn("FinalizationRejected", final_reject)
        self.assertRegex(final_reject, r"\bFinalizationRejected\s*=\s*true\b")

        release_request = _member_body(machine, "ReleaseRequested")
        release_expanded = " ".join(
            _expand_condition(block["cond"], _assignments(release_request))
            for block in _if_blocks(release_request)) + " " + release_request
        self.assertIn("FinalizationRejected", release_expanded)
        self.assertIn("CompletionRejected", release_expanded)
        self.assertIn("RunDirectiveKind.ReleaseBatch", release_request)

        release_ack = _member_body(machine, "ReleaseAcknowledged")
        self.assertIn("RunBatchStage.Released", release_ack)

        batch_ctor = _member_body(transition, "RunBatchState", constructor=True)
        batch_sessions = re.search(r"\bSessions\s*=\s*([^;]+);", batch_ctor)
        self.assertIsNotNone(batch_sessions)
        self.assertTrue(_is_readonly_copy(batch_sessions[1], batch_ctor, "sessions"),
                        "RunBatchState must expose a readonly copy of caller sessions.")

        normalize = _member_body(transition, "Normalize")
        normalize_returns = [part.strip() for part in
                             re.findall(r"\breturn\s+([^;]+);", normalize)]
        exposed = [expression for expression in normalize_returns
                   if "Array.Empty" not in expression]
        self.assertTrue(exposed)
        for expression in exposed:
            self.assertTrue(_is_readonly_copy(expression, normalize, "values"),
                            f"Normalize must return a readonly copy, got: {expression}")

        for source_code, prop in (
                (transition, "Sessions"),
                (plan, "Commands"),
                (transition, "DisplayHistory"),
                (transition, "ActiveBatch"),
                (transition, "Dedupe"),
                (transition, "Directives"),
                (transition, "EventIds"),
                (transition, "BatchIds"),
                (transition, "FactKeys"),
                (transition, "PublishedCompletionIds"),
                (transition, "PublishedBatchIds"),
                (transition, "ReleasedBatchIds")):
            self.assertNotRegex(
                source_code,
                rf"\b{prop}\s*\{{\s*get\s*;\s*(?:set|init)\s*;\s*\}}",
                f"{prop} must not have a public settable collection alias")

        for prop in ("Command", "Attempt", "Stage", "Prepared", "WriteIssued",
                     "StopReason", "StopVersion", "CompletionGateRequested",
                     "TerminalFact", "PendingOutcome", "AcceptedOutcome", "RejectedOutcome",
                     "FinalizationGateRequested", "Finalized", "FinalizationRejected",
                     "ReleaseIssued", "ActiveBatch", "Dedupe"):
            self.assertNotRegex(
                transition,
                rf"\b{prop}\s*\{{\s*get\s*;\s*(?:set|init)\s*;\s*\}}",
                f"{prop} must not have a fully public init or set accessor")

    def _assert_unbound_preparation_failure_closure(self):
        machine = source(CORE / "RunStateMachine.cs", keep_literals=False)
        fixture = source(RUNNER / "RunCoordinatorChecks.cs")
        request = _member_body(machine, "RequestCompletion")
        helper = _member_body(machine, "IsSettledPreparationFailureBeforeWrite")

        self.assertEqual(" ".join(helper.split()),
                         "return !session.WriteIssued && session.TerminalFact is { Kind: DispatchFactKind.PreparationFailed } "
                         "&& HasSettledTerminalFact(session, out _);")
        matches = " ".join(_member_text(machine, "MatchesOutcome").split())
        self.assertRegex(matches, r"=> outcome\.Settled && outcome\.Result == terminal\.State\.Execution &&")
        report = " ".join(_member_body(machine, "ReportFact").split())
        guard = ("if (!session.WriteIssued && fact.Kind is not (DispatchFactKind.Registered or "
                 "DispatchFactKind.PreparationFailed or DispatchFactKind.StopRequested)) "
                 "return Ignore(state, RunIgnoreReason.InvalidStage,")
        self.assertLess(report.index(guard) if guard in report else len(report), report.index("var factKey = FactKey(fact);"))
        self.assertIn(
            "var preparationFailedBeforeWrite = IsSettledPreparationFailureBeforeWrite(session);",
            request)
        preparation_guards = _guard_blocks(
            request,
            lambda expanded, block:
                "IsSettledPreparationFailureBeforeWrite" in expanded and
                "preparationFailedBeforeWrite" in block["cond"])
        self.assertTrue(any(
            "!session.Prepared" in block["cond"] and "RunIgnoreReason.InvalidStage" in block["cons"]
            for block in preparation_guards),
            "A settled pre-write preparation failure must not require a successful preparation event.")
        self.assertTrue(any(
            "session.Command.IsRemote" in block["cond"] and
            "session.Command.CommandId is null" in block["cond"] and
            "RunIgnoreReason.CommandNotBound" in block["cons"]
            for block in preparation_guards),
            "An unbound remote preparation failure must be allowed without a fabricated command ID.")
        self.assertTrue(any(
            "!session.WriteIssued" in block["cond"] and
            "RunIgnoreReason.InvalidStage" in block["cons"]
            for block in preparation_guards),
            "Only a pre-write preparation failure may bypass the write guard.")

        for marker in (
                "RequireCurrentBatch(",
                "RunIgnoreReason.StaleBatch",
                "RunIgnoreReason.StaleSession",
                "RunIgnoreReason.StaleCommand",
                "!string.Equals(session.Command.CommandId, outcome.CommandId, StringComparison.Ordinal)",
                "session.HasStopIntent && session.TerminalFact is null",
                "HasSettledTerminalFact(session, out var terminal)",
                "MatchesOutcome(terminal, outcome)"):
            self.assertIn(marker, request)

        for marker in (
                "var unboundPrepFact = MakeFact(",
                "DispatchFactKind.PreparationFailed, sequence: 1, result: DispatchExecutionResult.Failed",
                "RunEvent.ReportFact(unboundPrepFact",
                'RunEvent.RequestCompletion(unboundFailureOutcome, "uf-claim")',
                "Stop intent alone cannot complete an unbound session without a settled fact.",
                'RunEvent.RequestCompletion(fabricatedCommandOutcome, "uf-fake-command")',
                "unboundRequestDirective.CommandId is null",
                "unboundRequestDirective.Outcome is { CommandId: null, Settled: true }",
                'RunEvent.CompletionGateAccepted("batch-unbound-failure", "uf1", "uf-gate")',
                "RunDirectiveKind.RequestFinalizationGate",
                'RunEvent.FinalizationGateAccepted("batch-unbound-failure", "uf-final")',
                "RunDirectiveKind.PublishBatchCompletion"):
            self.assertIn(marker, fixture)

    def test_unbound_preparation_failure_closes_without_fabricated_command(self):
        self._assert_unbound_preparation_failure_closure()

    def test_unbound_preparation_failure_memory_counterexamples_are_rejected(self):
        machine_path = CORE / "RunStateMachine.cs"
        transition_path = CORE / "RunTransition.cs"

        def rejected(path, old, new, check):
            original = path.read_text(encoding="utf-8-sig")
            self.assertEqual(original.count(old), 1, old)
            changed = original.replace(old, new)
            real_read = Path.read_text

            def read_changed(file, *args, **kwargs):
                return changed if Path(file).resolve() == path.resolve() else real_read(file, *args, **kwargs)

            with patch.object(Path, "read_text", read_changed):
                with self.assertRaises(AssertionError):
                    check()

        closure = self._assert_unbound_preparation_failure_closure
        with self.subTest(counterexample="any-settled-fact"):
            rejected(machine_path, "session.TerminalFact is { Kind: DispatchFactKind.PreparationFailed }",
                     "session.TerminalFact is not null", closure)
        with self.subTest(counterexample="unsettled-outcome"):
            rejected(machine_path, "outcome.Settled &&", "true &&", closure)
        with self.subTest(counterexample="premature-progress"):
            rejected(machine_path, "fact.Kind is not (DispatchFactKind.Registered or DispatchFactKind.PreparationFailed "
                     "or DispatchFactKind.StopRequested)", "false", closure)
        with self.subTest(counterexample="require-remote-command"):
            rejected(
                machine_path,
                "if (session.Command.IsRemote && session.Command.CommandId is null && !preparationFailedBeforeWrite)",
                "if (session.Command.IsRemote && session.Command.CommandId is null)",
                closure)
        with self.subTest(counterexample="require-write"):
            rejected(
                machine_path,
                "if (!session.WriteIssued && !preparationFailedBeforeWrite)",
                "if (!session.WriteIssued)",
                closure)
        with self.subTest(counterexample="trust-caller-without-settled-fact"):
            rejected(
                machine_path,
                "HasSettledTerminalFact(session, out _);",
                "true;",
                closure)
        with self.subTest(counterexample="allow-missing-command-identity"):
            rejected(
                machine_path,
                "if (!string.Equals(session.Command.CommandId, outcome.CommandId, StringComparison.Ordinal))",
                "if (false)",
                closure)
        with self.subTest(counterexample="writable-history"):
            rejected(
                transition_path,
                "public string BatchId { get; }",
                "public string BatchId { get; init; }",
                self._assert_history_entry_is_read_only)
        with self.subTest(counterexample="unvalidated-history"):
            rejected(
                transition_path,
                "if (string.IsNullOrWhiteSpace(batchId))",
                "if (false)",
                self._assert_history_entry_is_read_only)

    def test_only_successful_host_registrations_feed_the_plan(self):
        lifecycle = source(APP / 'Application/Runs/RunLifecycle.cs')
        plan = method(self.owner, 'RegisterPlan')
        self.assertIn('RunLifecycle.RegisterManual(_batch, _observer, _sessions);', plan)
        self.assertEqual(method(lifecycle, 'RegisterManual').count('observer.Register(batch, session, "manual")'), 1)
        views = "\n".join(source(path) for path in VM.glob("MainViewModel*.cs"))
        self.assertNotRegex(views, r'_(?:runBatch|runObserver)\.Register\(|_sessions\.(?:Add|Clear)\(|new RunBatch\b')
        self.assertEqual(self.owner.count('_observer.Register('), 3)
        self.assertIn('_observer.Register(_batch, session, source)', plan)
        self.assertIn('RegisterPlan(plan, "manual")', method(self.owner, 'Start'))
        settings = method(self.owner, 'StartSettingsChannel')
        points = [settings.index(s) for s in ('BeginBatch();', 'if (!_observer.Register(_batch, session, "connect-and-run")) return;',
                                             'Replace(session);', 'launch(session);')]
        self.assertEqual(points, sorted(points))
        self.assertNotIn('foreach', settings)
        self.assertIn("StartCalendarSlotAsync", method(self.vm, "StartScopeAsync"))
        self.assertNotIn("ConnectAndRunAsync", self.vm)
        additional = method(self.owner, 'RegisterAdditional')
        points = [additional.index(s) for s in ('if (!_observer.Register(_batch, run, source))', 'return null;',
                  'Replace(run)', 'effects.SessionsChanged(') if s != 'return null;']
        self.assertEqual(points, sorted(points))
        self.assertIn('return null;', additional[points[0]:points[1]])
        self.assertIn('RegisterAdditional(entry.Channel, entry.Tasks.Count, "daily")', method(self.owner, 'AppendScheduled'))
        scope = method(self.owner, 'StartScopeAsync')
        points = [scope.index(s) for s in ('using (var registration = _registration.TryEnter())', 'RegisterAdditional(',
                  'appendOnly ? "mcp" : "scope"', 'SetRunning(true);', '"run.publish-start"', 'await effects.CheckAgents(')]
        self.assertEqual(points, sorted(points))
        self.assertIn('Step("run.publish-start", effects.Refresh); }', scope)
        self.assertNotIn('await ', scope[points[0]:points[4]])
        self.assertNotIn('Runs.StartCheckedAsync(plan)', self.vm)
        self.assertIn('AppendScheduled(', source(APP / 'ViewModels/MainViewModel.DailyOrchestration.cs'))
        register = method(self.adapter, "Register")
        self.assertIn('if (!batch.Register(session)) return false; Record("run.coordinator-register", batch.Id, () => {', register)
        self.assertIn("new RunCommandRequest(batch.Id, session.ChannelId, session.InstanceId, session.CommandId, session.IsRemote, session.Total)", register)
        self.assertIn("new RunPlanSnapshot(batch.Id, source, [command])", register)
        self.assertTrue(register.endswith("return true;"))
        self.assertNotIn("_sessions", self.service)
        self.assertNotIn("new RunPlanSnapshot", views)

    def test_accepted_host_decision_is_the_only_fact_source(self):
        self.assertIn('Runs.Observe(session, kind, eventSequence,', self.vm)
        self.assertIn('RunLifecycle.Observe(_batch, _observer, session, kind, sequence,', method(self.owner, 'Observe'))
        observe = method(source(APP / 'Application/Runs/RunLifecycle.cs'), 'Observe')
        self.assertIn('if (!batch.IsPending(session)) return;', observe)
        self.assertIn('var previous = batch.ObservedAttempt(session); var fact = new DispatchAttemptFact( '
                      'kind, identity, eventSequence, result, mayHaveBeenWritten, failureStage); '
                      'var decision = batch.Observe(session, fact); '
                      'observer.Observe(session.InstanceId, previous, fact, decision);', observe)
        self.assertNotIn('_runObserver.Observe(', self.vm)
        forward = method(self.adapter, "Observe")
        self.assertIn('if (decision.Ignored || previous is null) return; Record("run.coordinator-fact"', forward)
        self.assertIn("Coordinator.SubmitFact(sessionId, new RunFact(previous, input, decision))", forward)
        self.assertNotIn("DispatchAttempt.Decide", self.service)
        self.assertIn("DispatchAttempt.Decide(current, fact)", method(self.batch, "Observe"))
        submit = method(self.coordinator, "SubmitFact")
        for guard in ("fact.BatchId != batch.Id", "sessionId != fact.SessionId", "slot.Outcome is not null",
                      "!slot.Command.IsRemote", "slot.Command.ChannelId != fact.ChannelId", "slot.Command.CommandId !=",
                      "!ReferenceEquals(last.State, fact.Previous)"):
            self.assertLess(submit.index(guard), submit.index("batch.Record(slot, fact)"))

    def test_one_identity_index_and_bounded_observations(self):
        start = method(self.coordinator, "Start")
        self.assertLess(start.index("cancellationToken.ThrowIfCancellationRequested()"), start.index("_active = StartObservedBatch(plan, source)"))
        self.assertIn("Sessions.Values.Select(slot => slot.Command)", self.coordinator)
        self.assertIn("if (_settledSessions.Contains(command.SessionId) || Sessions.ContainsKey(command.SessionId)) return;",
                      self.coordinator)
        self.assertIn("_settledSessions.Add(result.SessionId);", self.coordinator)
        self.assertIn("command = command.Bind(boundId);", self.coordinator)
        self.assertNotRegex(self.coordinator, r"(?:List|Queue|Stack|LinkedList)<RunFact>|Dictionary<string, BatchState>|\.Last\(\)")
        self.assertIn("LastFact = fact, FactCount = slot.FactCount + 1", self.coordinator)
        self.assertIn("_completed.Count <= RetainedCompletions", self.coordinator)
        self.assertIn("Sessions.Remove(_completed.Dequeue())", self.coordinator)
        self.assertIn("if (_active?.Id == batchId) _active = null;", method(self.coordinator, "Release"))
        complete = method(self.coordinator, "Complete")
        for guard in ("!actualResult.Settled", "slot.Outcome is not null", "slot.Command.CommandId != actualResult.CommandId"):
            self.assertLess(complete.index(guard), complete.index("batch.Finish(slot, actualResult)"))

    def test_production_facade_forwards_every_operation_to_one_core(self):
        self.assertIn("private readonly RunHostStateMachine _state = new();", self.facade)
        self.assertNotIn("BatchState", self.facade)
        forwarders = {
            "Start": "plan, source, cancellationToken",
            "Stop": "scope, reason",
            "SubmitFact": "sessionId, fact",
            "GetSnapshot": "batchId",
            "GetSession": "batchId, sessionId",
            "CompletionCount": "batchId",
            "Complete": "sessionId, actualResult",
            "Release": "batchId",
        }
        for name, arguments in forwarders.items():
            self.assertIn(f"=> _state.{name}({arguments});", " ".join(self.facade.split()))
            self.assertEqual(self.facade.count(f"_state.{name}("), 1)
        self.assertNotIn("using Yomori.Services", self.coordinator)
        self.assertNotIn("using Yomori.Models", self.coordinator)

    def test_actual_start_policies_are_delegated_without_changing_dispatch_owners(self):
        actions = source(APP / "Services/RunHostActions.cs")
        self.assertIn("RunHostActions.FreezeLocalQueue(tasks)", method(self.vm, "StartLocalRunCore"))
        remote = method(self.vm, "RunChannelCoreAsync")
        self.assertLess(remote.index("RunHostActions.FreezeRemoteQueue(tasks)"),
                        remote.index("RunHostActions.OrderEnabledRemoteTasks(snapshot)"))
        self.assertIn("TaskCompatibilityGuard.IsEffectivelyEnabled(task)", actions)
        self.assertIn("TaskTypeResolver.IsFinish(task) ? 1 : 0", actions)
        self.assertEqual(actions.count("task.Clone()"), 2)
        wait = method(self.vm, "WaitForAgentOnlineAsync")
        self.assertIn("return await RunHostActions.WaitForAgentOnlineAsync(tag, seconds,", wait)
        self.assertIn("() => _agentSessions.IsOnline(channel), () => session.StopBeforeCommand, stillCurrent, AppendLog", wait)
        pure_wait = method(actions, "WaitForAgentOnlineAsync")
        self.assertLess(pure_wait.index("if (stillCurrent is not null && !stillCurrent()) return false;"),
                        pure_wait.index("if (isOnline()) return true;"))
        self.assertIn("return !stopBeforeCommand() && (stillCurrent is null || stillCurrent()) && isOnline();", pure_wait)
        self.assertNotRegex(actions, r"\b(?:WriteCommand|WriteStop|TryComplete|TryFinalize|NotificationService|AgentSessionGateway)\b")
        linked = project_paths(ET.parse(RUNNER / "RunnerMemoryChecks.csproj"), "Compile")
        self.assertEqual(linked[APP / "Services/RunHostActions.cs"], 1)

    def test_real_single_use_launch_directives_gate_local_and_remote_actions(self):
        admission = source(CORE / "RunLaunchAdmission.cs")
        reserve = method(admission, "TryReserve")
        self.assertIn("if (_reserved || !Matches(batchId, channelId, sessionId)", reserve)
        self.assertLess(reserve.index("_reserved = true;"), reserve.index("return true;"))
        take = method(admission, "TakeWrite")
        ordered = ("if (!_reserved || !Matches(batchId, channelId, sessionId)",
                   "_reservedCommandId != commandId",
                   "WriteIssued: false, Stage: RunSessionStage.Planned, HasStopIntent: false",
                   "RunEvent.BindCommand(batchId, sessionId, commandId)",
                   "RunEvent.SessionPrepared(batchId, sessionId)",
                   "RunDirectiveKind.WriteCommand", "write.BatchId != batchId",
                   "write.SessionId != sessionId", "write.CommandId != commandId",
                   "_state = prepared.State;", "return write;")
        offsets = [take.index(part) for part in ordered]
        self.assertEqual(offsets, sorted(offsets))
        ledger = source(CORE / "RunHostSettlementLedger.cs")
        self.assertIn("RunHostSettlementLedger<RdpChannelSession, RunPartResult> _settlements", self.batch)
        self.assertIn("_settlements.TryRegister(session, command)", self.batch)
        self.assertIn("_pending.Add(session, new RunLaunchAdmission(command))", method(ledger, "TryRegister"))
        self.assertIn("_settlements.TryReserveLaunch(session, session.ChannelId, session.InstanceId, commandId)", self.batch)
        self.assertIn("_settlements.TakeWriteDirective(session, session.ChannelId, session.InstanceId, commandId)", self.batch)
        self.assertIn("lock (_gate) return _pending.TryGetValue(session, out var admission)", method(ledger, "TakeWriteDirective"))
        self.assertIn("!session.StopBeforeCommand && !session.CompletionReported", self.batch)
        local = method(self.owner, 'StartLocal')
        self.assertLess(local.index("batch.TryReserveLaunch(session, commandId: null)"),
                        local.index("batch.TakeWriteDirective(session, commandId: null)"))
        self.assertLess(local.index("batch.TakeWriteDirective(session, commandId: null)"),
                        local.index("effects.StartLocal(session, tasks, batch)"))
        self.assertIn('StartLocalRunCore(session, tasks, batch)', self.effects)
        live = method(self.vm, "StartLocalRunCore")
        points = [live.index(step) for step in ("RaisePanelChanged();", "RunLifecycle.CanLaunchLocal(batch, session)",
                                               "new ScriptRunner(", "runner.RunAsync();", "session.MarkLocalRunnerStarted();")]
        self.assertEqual(points, sorted(points))
        start = method(self.owner, 'Start')
        self.assertLess(start.index('_registration.TryEnter()'), start.index('RegisterPlan(plan,'))
        plan = method(self.owner, 'RegisterPlan')
        for call in ('RunLifecycle.RegisterManual(', '_observer.Register('):
            self.assertLess(plan.index(call), plan.index('effects.SessionsChanged('))
        self.assertIn('RegisterPlan(plan, "scope")', method(self.owner, 'StartScopeAsync'))
        self.assertNotRegex(plan, r'OnPropertyChanged|RaiseSessionsChanged|MirrorActiveSession')
        self.assertIn('void IRunSessionEffects.SessionsChanged(', self.vm)
        self.assertIn('RaiseSessionsChanged();', self.vm.split('void IRunSessionEffects.SessionsChanged(')[1].split('private bool UseModel')[0])
        remote = method(self.vm, "RunChannelAsync")
        self.assertLess(remote.index("batch.TryReserveLaunch(session, commandId)"),
                        remote.index("RunChannelCoreAsync(batch, session, tasks, commandId, policy, calendar, sharing!.Token)"))
        core = method(self.vm, "RunChannelCoreAsync")
        self.assertLess(core.index("!ReferenceEquals(batch, _runBatch) || !batch.IsPending(session)"),
                        core.index("Runs.AuthorizeRemote(batch, session, command.Id)"))
        self.assertLess(core.index("Runs.AuthorizeRemote(batch, session, command.Id)"),
                        core.index("WriteRemoteCommand(session, command,"))
        self.assertEqual(core.count('Runs.AuthorizeRemote(batch, session, command.Id)'), 1)
        self.assertEqual(self.owner.count('batch.TakeWriteDirective(session, commandId)'), 1)
        self.assertIn('session.IsRemote && CanWrite(batch, session) &&', self.owner)
        self.assertIn("!batch.IsLaunchReserved(session)", local)
        self.assertIn("!batch.IsLaunchReserved(session)", remote)
        cancel = method(admission, "CancelBeforeWrite")
        self.assertIn("WriteIssued: false", cancel)
        self.assertIn('RunEvent.Stop(_registered.BatchId, _registered.SessionId, "host-stop-before-write")', cancel)
        self.assertIn("stopped.Accepted && !stopped.HasInstructions", cancel)
        after_observation = core[core.index("ObserveDispatchFact(session, DispatchFactKind.WriteStarted"):]
        self.assertLess(after_observation.index("!ReferenceEquals(batch, _runBatch) || !batch.IsPending(session)"),
                        after_observation.index("WriteRemoteCommand(session, command,"))
        self.assertLess(after_observation.index("session.StopBeforeCommand || lateIssue is not null"),
                        after_observation.index("WriteRemoteCommand(session, command,"))
        self.assertLess(after_observation.index("CalendarLaunchIssue(session, calendar, requireOnline: true)"),
                        after_observation.index("calendar.MayHaveSent = true"))
        self.assertIn('var owned = Runs.CanWrite(batch, session) &&', after_observation)
        self.assertIn('ReferenceEquals(batch, _batch) && batch.IsPending(session) && !batch.AbortRequested', self.owner)
        self.assertIn('!session.StopBeforeCommand && !session.CompletionReported', self.owner)
        self.assertIn("CalendarSessionOwnedBy(session, calendar, batch.Id)", after_observation)
        self.assertIn('calendarGeneration ?? stallGeneration, TransportStillOwned,', after_observation)
        dispatch = source(APP / 'Application/Runs/RemoteDispatch.cs')
        self.assertEqual(dispatch.count('RunHostActions.AttemptCommandWrite('), 1)
        self.assertIn('gateway.WriteCommand(command, onTransportWritten), out transportWritten, stillOwned)', dispatch)
        self.assertIn("if (!RunHostActions.ShouldAwaitCommandReceipt(sent, transportWritten))", after_observation)
        self.assertIn("internal static bool ShouldAwaitCommandReceipt(bool sent, bool transportWritten) => sent || transportWritten;",
                      source(APP / "Services/RunHostActions.cs"))
        gateway = source(APP / "Services/RdpChannelSession.cs")
        self.assertIn("lock (ownership.SyncRoot)", gateway)
        self.assertIn("if (stillOwned is not null && !stillOwned()) return false;", gateway)
        self.assertLess(gateway.index("if (stillOwned is not null && !stillOwned()) return false;"),
                        gateway.index("var sent = write(() => { confirmed = true; });"))
        self.assertIn("run.CompletionReported || !_settlements.TryCancelPendingLaunch(run)",
                      method(self.batch, "RequestScopeStop"))
        self.assertIn('_batch.RequestScopeStop(run, scriptOnly', self.owner)
        checks = source(RUNNER / "RunCoordinatorChecks.cs")
        self.assertIn("CheckLaunchAdmissions();", method(checks, "Run"))
        launch = method(checks, "CheckLaunchAdmissions")
        for expected in ("batch.TakeWriteDirective(remote, \"C2\") is null",
                         "other.StopBeforeCommand = true;", "batch.TakeWriteDirective(local, null) is null",
                         'stale.TakeWrite("old", "channel", "later", "C") is null',
                         "batch.AbortRequested && !batch.StoppedOrError && !batch.TryFinalize()",
                         "batch.EndedAt == end && !batch.TryFinalize()"):
            self.assertIn(expected, launch)

    def test_remote_completion_composition_uses_host_evidence_without_owning_settlement(self):
        actions = source(APP / "Services/RunHostActions.cs")
        self.assertIn('BuildSessionCompletion(session, tick, completion == DispatchExecutionResult.Stopped, correlation)', self.vm)
        aggregation = method(source(APP / 'Application/Runs/RemoteDispatch.cs'), 'BuildSessionCompletion')
        self.assertIn('RunHostActions.BuildRemoteCompletion(session.DisplayName, tick.Status, session.Events, session.StallReasons, stopped, abnormal)', aggregation)
        self.assertNotRegex(aggregation, r'\b(?:TryComplete|TryFinalize|WriteStop|NotificationService)\b')
        self.assertNotIn("CollectSessionAbnormalReasons", self.vm)
        compose = method(actions, "BuildRemoteCompletion")
        self.assertLess(compose.index("status?.Events.LastOrDefault(e => e.Kind == RdpEventKinds.Finished)?.Message"),
                        compose.index("status!.StatusText"))
        self.assertRegex(compose, r'if \(stopped\) \{ summary = "[^"]+"; \}')
        self.assertIn("abnormal ? CollectSessionAbnormalReasons(cumulativeEvents, stallReasons, status) : null", compose)
        reasons = method(actions, "CollectSessionAbnormalReasons")
        self.assertIn("cumulativeEvents.Count > 0 ? cumulativeEvents : status?.Events", reasons)
        self.assertIn("if (!reasons.Contains(line) && reasons.Count < RunSummary.MaxReasons)", reasons)
        self.assertNotRegex(compose + reasons, r"\b(?:NotificationService|TryComplete|TryFinalize|WriteStop|AgentSessionGateway)\b")
        self.assertIn("var composed = RunHostActions.BuildRemoteCompletion(", method(source(RUNNER / "RunCoordinatorChecks.cs"), "CheckHostActions"))

    def test_host_settlement_ledger_accepts_only_pending_actual_results_and_finalizes_once(self):
        ledger = source(CORE / "RunHostSettlementLedger.cs")
        self.assertIn("Dictionary<TSession, RunLaunchAdmission> _pending = new(ReferenceEqualityComparer.Instance)", ledger)
        self.assertIn("ConditionalWeakTable<TSession, object> _retired", ledger)
        self.assertIn("!_finalized && !_pending.ContainsKey(session) && !_retired.TryGetValue(session, out _)", ledger)
        self.assertIn("if (!CanRegisterLocked(session) || command.BatchId != _batchId) return false;", method(ledger, "TryRegister"))
        self.assertIn("lock (_gate)", method(ledger, "TryRegister"))
        self.assertIn("lock (_gate) return _results.ToArray();", ledger)
        accept = method(ledger, "TryAcceptHostResult")
        self.assertIn("lock (_gate) { if (!_pending.Remove(session)) return false; _retired.Add(session, RetiredMarker); _results.Add(actualResult); return true; }", accept)
        self.assertIn("lock (_gate) { if (_pending.Count != 0 || _results.Count == 0 || _finalized) return false; _finalized = true; return true; }", method(ledger, "TryFinalize"))
        self.assertIn("if (!_pending.TryGetValue(session, out var admission)) return false; admission.CancelBeforeWrite(); return true;", method(ledger, "TryCancelPendingLaunch"))
        host_complete = method(self.batch, "TryComplete")
        self.assertLess(host_complete.index("_settlements.TryAcceptHostResult(session, result)"), host_complete.index("session.MarkCompletionReported()"))
        self.assertLess(host_complete.index("session.MarkCompletionReported()"), host_complete.index("CompareCompletion(session, result)"))
        self.assertIn("internal bool TryFinalize() => _settlements.TryFinalize();", self.batch)
        self.assertNotRegex(ledger, r"\b(?:RunStateMachine|RunFact|RunOutcome|WriteStop|MarkCompletionReported|NotificationService|RdpChannelSession|FailureLog)\b")
        checks = source(RUNNER / "RunCoordinatorChecks.cs")
        self.assertIn("CheckHostSettlementLedger();", method(checks, "Run"))
        cases = method(checks, "CheckHostSettlementLedger")
        for expected in ("!ledger.TryFinalize()", "!ledger.TryRegister(remote, remoteCommand)",
                         "ReferenceEquals(beforeAppend[0], firstResult)", "ledger.TryRegister(replacement, replacementCommand)",
                         "!ledger.TryAcceptHostResult(remote, secondResult)", "ledger.TryFinalize() && !ledger.TryFinalize()",
                         "registered == 1 && reserved == 1 && writes == 1 && completed == 1"):
            self.assertIn(expected, cases)

    def test_local_runner_queued_callbacks_are_scoped_to_current_batch_and_instance(self):
        scoped = method(self.vm, "PostLocalRunner")
        ordering = ("var batch = _runBatch;", "Post(() =>",
                    "!ReferenceEquals(batch, _runBatch)", "!ReferenceEquals(_runner, sender)",
                    "LocalGroup is not { } session", "!batch.IsPending(session)", "action();")
        offsets = [scoped.index(part) for part in ordering]
        self.assertEqual(offsets, sorted(offsets))
        for name in ("OnRunnerLogged", "OnRunnerStatus", "OnRunnerProgress", "OnRunnerElapsed",
                     "OnRunnerTaskStarted", "OnRunnerTaskLaunchSucceeded", "OnRunnerTaskError",
                     "OnRunnerTaskCompleted", "OnRunnerFinished"):
            self.assertIn("=> PostLocalRunner(sender, () =>", _member_text(self.vm, name), name)
        shutdown = method(self.vm, "OnRunnerShutdownPrompt")
        self.assertLess(shutdown.index("!ReferenceEquals(Volatile.Read(ref _runner), sender)"),
                        shutdown.index("ShutdownService.ScheduleAsync(delay)"))
        self.assertLess(shutdown.index("!ReferenceEquals(batch, _runBatch)"),
                        shutdown.index("ShutdownPromptRequested?.Invoke"))

    def test_stops_and_completion_cannot_bypass_host_actions(self):
        stop = method(self.owner, 'Stop')
        self.assertIn('=> Runs.Stop(null, stopScriptOnly);', self.vm)
        self.assertIn('=> Runs.Stop(id, stopScriptOnly);', self.vm)
        lifecycle = source(APP / 'Application/Runs/RunLifecycle.cs')
        self.assertIn('RunLifecycle.StopAll(batch, _observer, _sessions, scriptOnly,', stop)
        self.assertIn('effects.CancelReturn, (scope, only) => RequestStop(scope, only));', stop)
        self.assertIn('_controllerSessionReturn.CancelPending()', self.effects)
        self.assertIn('else if (Active(id) is { } run && batch.IsPending(run))', stop)
        self.assertTrue(stop.endswith('else return _preflight?.Remove(id) == true; effects.Refresh(); return accepted;'))
        self.assertEqual(stop.count('effects.Refresh();'), 1)
        stop_all = method(lifecycle, 'StopAll')
        self.assertTrue(stop_all.startswith('batch.RequestAbort(); var owned = sessions.ToArray(); cancelCalendar(); '
                                            'observer.Stop(batch.Id, scriptOnly); if (!current()) return; cancelReturn();'))
        self.assertIn('foreach (var run in owned) { if (!current()) return; if (batch.IsPending(run)) stop(run, scriptOnly);', stop_all)
        self.assertEqual(stop_all.count('stop(run, scriptOnly)'), 1)
        self.assertIn('accepted = RunLifecycle.StopScope(batch, _observer, run, scriptOnly, '
                      '() => ReferenceEquals(batch, _batch), RequestStop);', stop)
        self.assertIn("observer.Stop(run.InstanceId, scriptOnly); return current() && batch.IsPending(run) && request(run, scriptOnly);",
                      method(lifecycle, "StopScope"))
        self.assertIn('_batch.RequestScopeStop(run, scriptOnly, () => Observe(run, DispatchFactKind.StopRequested), '
                      'effects.StopLocal, () => effects.StopRejected(run))', ' '.join(self.owner.split()))
        self.assertIn('IRunSessionEffects.StopLocal() => _runner?.RequestStop()', self.effects)
        request = method(self.batch, "RequestScopeStop")
        self.assertTrue(request.startswith("if (run.CompletionReported || !_settlements.TryCancelPendingLaunch(run)) return false; "
                                           "observeStop();"),
                        request)
        self.assertIn("if (!run.IsRemote) { if (run.StopBeforeCommand) return false; "
                      "run.StopBeforeCommand = true; requestLocalStop(); }", request)
        self.assertIn("else if ((!run.StopPending || run.StopGiveUp || escalateFullStop) && "
                      "run.WriteStop(emergency: false, out _, stopScriptOnly)) { "
                      "run.MarkStopping(emergency: false, now?.Invoke() ?? DateTimeOffset.Now, stopScriptOnly);", request)
        self.assertNotIn("Outcome =", method(self.coordinator, "Stop"))
        finish = method(self.owner, 'Complete')
        self.assertIn('=> Runs.Complete(session, result, correlation, publish);', self.vm)
        self.assertIn('if (!RunLifecycle.CompletePart(batch, _observer, session, result, correlation,', finish)
        complete = method(lifecycle, 'CompletePart')
        self.assertIn('!batch.TryCompleteAndRetire(session, result, releaseCalendar, () => observer.Complete(batch, session, result), endStall, session.ReleaseEndpointLease)) return false;', complete)
        self.assertIn('if (!TryComplete(session, result)) return false; try { RetireStep("run.release-calendar-session", releaseCalendar); '
                      'RetireStep("run.observe-part-completion", observeCompletion); RetireStep("run.release-stall-preview", endStall); } '
                      'finally { RetireStep("run.release-endpoint-lease", releaseEndpointLease); } return true;',
                      method(self.batch, "TryCompleteAndRetire"))
        self.assertIn('if (!batch.TryFinalizeAndRetire(cancelCalendar, () => observer.Release(batch.Id))) return false;', complete)
        self.assertIn('() => effects.CancelCalendar("dispatch.calendar-convergence-complete", batch.Id))) return;', finish)
        self.assertIn('if (!TryFinalize()) return false; RetireStep("run.release-calendar-batch", cancelCalendar); '
                      'RetireStep("run.release-batch-observation", releaseObservation); return true;',
                      method(self.batch, "TryFinalizeAndRetire"))
        self.assertIn("RetirementFailureCount++;", method(self.batch, "RetireStep"))
        self.assertLess(complete.index('PublishAccepted('), complete.index('batch.TryFinalizeAndRetire('))
        publish = method(source(APP / 'Application/Runs/RunLifecycle.cs'), 'PublishAccepted')
        self.assertLess(publish.index('publish is not null'), publish.index('if (!current()) return false;'))
        self.assertIn('if (batch.PendingCount == 0) return true;', publish)
        self.assertIn('if (selectNext is not null && current())', publish)
        self.assertLess(finish.index('RunLifecycle.CompletePart('), finish.index('effects.FinalizeBatch(batch)'))
        self.assertLess(finish.index('effects.FinalizeBatch(batch)'), finish.index('SetRunning(false)'))
        self.assertIn('FinalizeRunSummary(batch)', self.vm.split('void IRunSessionEffects.FinalizeBatch(')[1].split('void IRunSessionEffects.Finished(')[0])
        self.assertLess(complete.index('batch.TryFinalizeAndRetire('), complete.index('batch.MarkEnded(DateTimeOffset.Now);'))
        self.assertIn('effects.AutoExit && !batch.StoppedOrError', finish)
        self.assertIn('IRunSessionEffects.AutoExit => Config.AutoExitAfterDone', self.effects)
        self.assertIn("MarkStoppedOrError();", request)
        self.assertIn("if (result.Abnormal || result.Stopped) MarkStoppedOrError();", self.batch)
        self.assertIn("private bool _runAbortRequested => _runBatch.AbortRequested;", self.vm)
        self.assertIn("private DateTimeOffset _runStartedAt => _runBatch.StartedAt;", self.vm)
        self.assertIn("private DateTimeOffset? _runEndedAt => _runBatch.EndedAt;", self.vm)
        self.assertIn('_observer.Release(_batch.Id); _batch = new RunBatch { StartedAt = DateTimeOffset.Now };', method(self.owner, 'BeginBatch'))
        self.assertEqual((self.vm + self.owner + lifecycle).count('batch.TryCompleteAndRetire('), 1)
        self.assertEqual((self.vm + self.owner + lifecycle).count('batch.TryFinalizeAndRetire('), 1)
        self.assertNotIn('batch.TryComplete(', self.vm + self.owner)
        self.assertNotIn('batch.TryFinalize(', self.vm + self.owner)
        self.assertEqual(method(self.batch, "TryCompleteAndRetire").count("TryComplete("), 1)
        self.assertEqual(method(self.batch, "TryFinalizeAndRetire").count("TryFinalize("), 1)
        self.assertEqual(self.vm.count("FinalizeRunSummary(batch)"), 1)
        report = method(self.vm, "ReportSessionCompletion")
        self.assertEqual(report.count("PublishSessionCompletion("), 1)
        self.assertIn("PublishSessionCompletion(session, result.Summary, correlation, finishMode);", report)
        publish = method(self.vm, "PublishSessionCompletion")
        self.assertEqual(publish.count("NotificationService.ShowSummary("), 1)
        self.assertTrue(publish.startswith('RunCompletionStep("dispatch.channel-completion-notification", commandId, () => { '
                                           'if (RdpSettings.NotifyOnChannelDone && !NotificationService.ShowSummary('))
        self.assertRegex(publish, r'NotificationService\.ShowSummary\(\$"[^"]+", summary, commandId\)\) \{')

    def test_observation_failures_are_guarded_including_construction(self):
        guard = method(self.adapter, "Record")
        self.assertIn("try { observation(); } catch (Exception error)", guard)
        self.assertIn("localOnly: true, coalesce: true", guard)
        self.assertNotIn("throw", guard)
        adapter = " ".join(self.adapter.split())
        for stage, action in (("register", "new RunCommandRequest("), ("stop", "Coordinator.Stop("),
                              ("fact", "new RunFact("), ("complete", "new RunOutcome("), ("release", "Coordinator.Release(")):
            call = adapter.split(f'Record("run.coordinator-{stage}",', 1)[1].split("Record(", 1)[0]
            self.assertLess(call.index("() =>"), call.index(action))
        reject = method(self.adapter, "Reject")
        self.assertIn("Interlocked.Increment(ref _failureCount);", reject)
        self.assertIn("FailureLog.Write(operation, correlation: correlation, code: 1, level: FailureLog.Level.Warning, "
                      "localOnly: true, coalesce: true);", reject)
        self.assertNotIn("throw", reject)
        self.assertIn('if (!Coordinator.SubmitFact(sessionId, new RunFact(previous, input, decision))) '
                      'Reject("run.coordinator-fact-rejected", sessionId);', adapter)
        self.assertIn("if (!Coordinator.Complete(session.InstanceId, outcome) && "
                      "Coordinator.GetSession(batch.Id, session.InstanceId)?.Outcome is null) "
                      'Reject("run.coordinator-complete-rejected", batch.Id);', adapter)
        self.assertIn("batch.ObservedAttempt(session)?.Identity", adapter)
        self.assertNotRegex(self.service + self.coordinator, r"\b(?:WriteCommand|WriteConditionalCommand|WriteStop|TryComplete|TryFinalize|"
                            r"NotificationService|IRdpChannelGateway|ScriptRunner|StartRdpPolling|PollChannelAsync)\b")
        for name in ("RunChannelCoreAsync", "PollChannelAsync", "ApplyChannelTick", "ReportSessionCompletion",
                     "FinalizeRunSummary", "StartLocalRunCore"):
            self.assertNotIn("_runObserver", method(self.vm, name))
        self.assertNotIn('_observer', method(self.owner, 'StartLocal'))

    def test_runner_links_the_production_sources_once_and_exercises_both_paths(self):
        tree = ET.parse(RUNNER / "RunnerMemoryChecks.csproj")
        self.assertEqual(tree.findtext(".//EnableDefaultCompileItems"), "false")
        self.assertEqual(project_paths(tree, "ProjectReference")[CORE.parents[1] / "Yomori.Core.csproj"], 1)
        compiled = project_paths(tree, "Compile")
        for path in (RUNNER / "RunCoordinatorChecks.cs", RUNNER / "Program.cs", APP / "Services/RunCoordinator.cs",
                     APP / "Services/RunBatch.cs", APP / "Services/RdpChannelSession.cs"):
            self.assertEqual(compiled[path], 1, path)
        for contract in CONTRACTS:
            self.assertEqual(compiled[CORE / f"{contract}.cs"], 0)
        default = default_tests(RUNNER / "Program.cs", asynchronous=True)
        self.assertEqual(default.count('("", () => { RunCoordinatorChecks.Run(); return Task.CompletedTask; })'), 1)
        self.assertEqual(sum(item.count("RunCoordinatorChecks.Run();") for item in default), 1)
        fixture = RUNNER / "RunCoordinatorChecks.cs"
        checks = source(fixture, keep_literals=False)
        # Each scenario needs a real assertion in its executing scope. A smoke
        # check alongside a deferred lambda or local function is insufficient.
        cases = {
            "CheckRunStateMachine": (),
            "CheckPlanAndCancellation": (
                "plan.Commands.Single() == one", 'coordinator.GetSnapshot("") is null',
                'replayAgain.Commands.Count == RunCoordinator.RetainedCompletions && '
                '!replay.SubmitFact("", replayFact) && !replay.Complete("", retiredOutcome) && '
                'replay.CompletionCount("") == completions'),
            "CheckFirstLocalRegistration": (
                'observer.Register(batch, local, "") && observer.FailureCount == 0 && '
                'Slot(observer, batch, local).Command is { IsRemote: false, ChannelId: "" }',
                "batch.TryFinalize() && !batch.TryFinalize()"),
            "CheckLaunchAdmissions": (
                'batch.TakeWriteDirective(remote, "") is null && !batch.TryReserveLaunch(remote, null) && '
                'batch.TryReserveLaunch(remote, "") && !batch.TryReserveLaunch(remote, "") && '
                'batch.TakeWriteDirective(remote, "") is null',
                'batch.TakeWriteDirective(other, "") is null',
                'batch.TryReserveLaunch(local, null) && '
                'batch.TakeWriteDirective(local, null) is { Kind: RunDirectiveKind.WriteCommand, CommandId: null } && '
                'batch.TakeWriteDirective(local, null) is null'),
            "CheckHostSettlementLedger": (
                "!ledger.TryFinalize() && ledger.PendingCount == 0 && ledger.Results.Count == 0",
                "registered == 1 && reserved == 1 && writes == 1 && completed == 1 && raced.Results.Count == 1 && "
                "raced.PendingCount == 0 && !raced.TryRegister(owner, cmd) && raced.TryFinalize()"),
            "CheckHostActions": (
                "!stale && onlineChecks == 0 && delays == 0",
                "!stopped && delays == 0",
                "!timeout && delays == 2",
                "RunHostActions.AttemptCommandWrite(() => { writes++; return true; }, receipts.Add) && "
                "writes == 3 && receipts.SequenceEqual(new bool?[] { false, null })",
                "!postTransportSent && transportWritten && postTransportReceipts.SequenceEqual(new bool?[] { false }) && "
                "RunHostActions.ShouldAwaitCommandReceipt(postTransportSent, transportWritten)",
                "!RunHostActions.ShouldAwaitCommandReceipt(false, false) && "
                "RunHostActions.ShouldAwaitCommandReceipt(true, false) && RunHostActions.ShouldAwaitCommandReceipt(true, true)"),
            "CheckRegistrationAndOwnership": (
                "ReferenceEquals(unbound, coordinator.GetSnapshot(batch.Id)) && Slot(observer, batch, session).FactCount == 0",
                "batch.TryFinalize() && !batch.TryFinalize() && coordinator.CompletionCount(batch.Id) == 3",
                '!coordinator.Stop(session.InstanceId, "") && ReferenceEquals(completed, Slot(observer, batch, session)) && '
                "coordinator.CompletionCount(batch.Id) == 1"),
            "CheckStartupAndFailures": (
                "Slot(observer, batch, preflight).LastFact?.State.Delivery == DispatchDeliveryEvidence.None && "
                "!batch.TryFinalize() && batch.PendingCount == 3",
                "Slot(observer, batch, running).Outcome is null && batch.PendingCount == 1 && !batch.TryFinalize()",
                "completedBeforeStop == 1 && batch.Results.Count == completedBeforeStop && pendingBeforeStop == 3",
                "!batch.TryFinalize() && observer.Coordinator.CompletionCount(batch.Id) == completedBeforeStop && "
                "batch.Results.Count == completedBeforeStop && batch.PendingCount == pendingBeforeStop"),
            "CheckRetentionAndRelease": (
                "last is { FactCount: 513, LastFact.EventSequence: 512 }",
                "coordinator.GetSnapshot(batch.Id) is null && coordinator.GetSession(batch.Id, anchor.InstanceId) is null && "
                '!coordinator.SubmitFact(anchor.InstanceId, last.LastFact!) && !coordinator.Stop(batch.Id, "")'),
            "CheckObserverFailures": (
                "observer.FailureCount == 3 && observer.Coordinator.CompletionCount(batch.Id) == 1 && batch.TryFinalize() && "
                "!batch.TryFinalize() && batch.Results.Count == 1",
                "observer.FailureCount == 5 && observer.Coordinator.GetSession(unregistered.Id, orphan.InstanceId) is null && "
                "observer.Coordinator.GetSnapshot(orphanBatch.Id) is null",
                'rows.Length == 5 && rows.Count(line => line.Contains(batch.Id, StringComparison.Ordinal)) == 3 && '
                'rows.Any(line => line.Contains("", StringComparison.Ordinal) && '
                'line.Contains(orphan.InstanceId, StringComparison.Ordinal)) && '
                'rows.Any(line => line.Contains("", StringComparison.Ordinal) && '
                'line.Contains(orphanBatch.Id, StringComparison.Ordinal)) && '
                'rows.All(line => !line.Contains("", StringComparison.Ordinal))'),
        }
        entry = statements(method(source(fixture), "Run"))
        self.assertEqual(entry[:-1], [f"{case}();" for case in cases] + [
            "var baseline = Replay(false);", "var observed = Replay(true);"])
        self.assertEqual(assertion_condition(entry[-1], "Check"),
                         'baseline == observed && observed == new Trace("C1,C2", "C2", "C1,C2", 3, 2, 1, 1)')
        for case, required in cases.items():
            body = method(checks, case)
            self.assertNotRegex(body, r"\breturn\s*;", case)
            direct = statements(body)
            if case == "CheckObserverFailures":
                blocks = [part for part in direct if part.startswith("try {")]
                self.assertEqual(len(blocks), 1, case)
                direct = statements(blocks[0][len("try {"):-1])
            if case == "CheckStartupAndFailures":
                stop_markers = (
                    "Settle(batch, observer, preflight, Failed);",
                    "var completedBeforeStop = observer.Coordinator.CompletionCount(batch.Id);",
                    "var pendingBeforeStop = batch.PendingCount;",
                    "observer.Stop(cancelled.InstanceId, true);",
                    'Observe(batch, observer, cancelled, DispatchFactKind.StopRequested, "");',
                )
                positions = [direct.index(part) for part in stop_markers]
                self.assertEqual(positions, sorted(positions), case)
            conditions = [assertion_condition(part, "Check") for part in direct if part.startswith("Check(")]
            for condition in required:
                self.assertIn(condition, conditions, case)
        self.assertEqual(method(checks, "Check"), "if (!condition) throw new InvalidOperationException(message);")
        replay = method(checks, "Replay")
        self.assertEqual(replay.count("return "), 1)
        self.assertTrue(replay.startswith("var observer = enabled ? new RunCoordinatorObserver() : null;"))
        self.assertEqual(statements(replay)[-1],
                         'return new(string.Join("", gateway.Writes), string.Join("", gateway.Stops), '
                         'string.Join("", gateway.Releases), batch.Results.Count, publications, '
                         'batch.Results.Count(part => part.Stopped), summaries);')
        for marker in ("batch.TryComplete(", "batch.TryFinalize()", "session.Gateway.WriteCommand(", "second.WriteStop(",
                       "observer.Release(", "observer.Coordinator.CompletionCount(", "Observe(batch, observer,"):
            self.assertIn(marker, replay)
        self.assertIn("var decision = batch.Observe(session, input);", method(checks, "Observe"))
        self.assertNotIn("NotificationService", checks)


if __name__ == "__main__":
    unittest.main()
