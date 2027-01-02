"""P8 source checks. No script, process, agent or Windows API is executed.

Local cleanup and remote stall cleanup have separate scopes and failure paths.
"""

from pathlib import Path
from collections import Counter, namedtuple
import fnmatch
import glob
import os
import re
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

if __package__:
    from .verify_tasks_script_settings import mask_csharp, matching_delimiter
else:
    from verify_tasks_script_settings import mask_csharp, matching_delimiter


WINUI = Path(__file__).resolve().parents[1]
APP = WINUI / "src/Yomori.App"
AGENT = WINUI / "agent-rs/src"
PROCESS = APP / "Services/Scripting/ScriptTaskProcess.cs"
RUNNER = APP / "Services/ScriptRunner.cs"
SUBTASK = APP / "Services/Scripting/ScriptSubtaskService.cs"
STEP = APP / "Services/Scripting/ScriptTaskStepService.cs"
TIMEOUT = APP / "Services/Scripting/ScriptTaskTimeout.cs"
EXIT_CLEANUP = APP / "Services/Scripting/ScriptTaskExitCleanup.cs"
MANUAL_STOP = APP / "Services/Scripting/ScriptManualStopVerification.cs"
RUNNER_CHECKS = WINUI / "tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj"


_CS_TOKEN = re.compile(r"::|=>|==|!=|<=|>=|&&|\|\||\?\?|\?\.|[A-Za-z_]\w*|\d+|[^\s]")
_TYPE_DECL = re.compile(
    r"(?:^|(?<=[{};]))[ \t]*(?:(?:public|private|internal|protected|static|sealed|abstract|partial|"
    r"readonly|ref|file|unsafe|new)\s+)*"
    r"(?P<kind>record\s+struct|record\s+class|record|class|struct|interface)\s+"
    r"(?P<name>[A-Za-z_]\w*)\b",
    re.M,
)
_TYPE_MEMBER = re.compile(
    r"^(?:(?:public|private|internal|protected|static|sealed|abstract|partial|readonly|"
    r"ref|file|unsafe|new)\s+)*(?:record\s+struct|record\s+class|record|class|struct|interface)\s+"
    r"[A-Za-z_]\w*\b"
)
_NON_METHOD_NAMES = {
    "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "fixed",
    "checked", "unchecked", "new", "return", "static", "public", "private", "internal",
    "protected", "sealed", "abstract", "partial", "readonly", "ref", "unsafe",
    "operator", "base", "this", "record", "class", "struct", "interface", "where",
}
_MODIFIER_TOKENS = {
    "public", "private", "internal", "protected", "static", "sealed", "abstract",
    "partial", "readonly", "unsafe", "new", "extern", "virtual", "override",
    "async", "file",
}
_CONTROL_WORDS = {
    "if", "for", "foreach", "while", "switch", "try", "using", "lock", "throw",
    "yield", "var", "do", "else", "catch", "finally",
}
_CLEANUP_TYPES = (
    "ProcessIdentity", "CleanupTargets", "TaskProcessTracker",
    "TaskCleanupService", "PinnedProcesses",
)
_WRAPPER_HEADERS = {
    "ProcessIdentity": "internal record struct ProcessIdentity",
    "CleanupTargets": "internal sealed class CleanupTargets",
    "TaskProcessTracker": "internal sealed class TaskProcessTracker",
    "TaskCleanupService": "internal static class TaskCleanupService",
    "PinnedProcesses": "private sealed class PinnedProcesses(string correlation) : IDisposable",
}
_KERNEL_HEADERS = {
    "ProcessIdentity": "internal readonly record struct ProcessIdentity("
                        "int Pid, long Created, uint SessionId, string ImageName)",
    "CleanupTargets": "internal sealed class CleanupTargets("
                      "IEnumerable<ProcessIdentity> identities, bool complete)",
    "TaskProcessTracker": "internal sealed class TaskProcessTracker("
                          "IEnumerable<int> before, bool complete, long launchedAt, uint sessionId)",
    "TaskCleanupService": "internal static class TaskCleanupService",
    "PinnedProcesses": "internal sealed class PinnedProcesses(string correlation) : IDisposable",
}
_WRAPPER_MEMBERS = {
    "ProcessIdentity": (
        "private ScriptTaskProcess.ProcessIdentity _value;",
        "public ProcessIdentity(int Pid, long Created, uint SessionId, string ImageName) "
        "=> _value = new ScriptTaskProcess.ProcessIdentity(Pid, Created, SessionId, ImageName);",
        "public int Pid { get => _value.Pid; init => _value = _value with { Pid = value }; }",
        "public long Created { get => _value.Created; init => _value = _value with { Created = value }; }",
        "public uint SessionId { get => _value.SessionId; init => _value = _value with { SessionId = value }; }",
        "public string ImageName { get => _value.ImageName; init => _value = _value with { ImageName = value }; }",
        "public void Deconstruct(out int Pid, out long Created, out uint SessionId, out string ImageName) "
        "{ Pid = _value.Pid; Created = _value.Created; SessionId = _value.SessionId; ImageName = _value.ImageName; }",
        "public static implicit operator ScriptTaskProcess.ProcessIdentity(ProcessIdentity value) => value._value;",
        "public static implicit operator ProcessIdentity(ScriptTaskProcess.ProcessIdentity value) "
        "=> new(value.Pid, value.Created, value.SessionId, value.ImageName);",
    ),
    "CleanupTargets": (
        "private readonly ScriptTaskProcess.CleanupTargets _targets;",
        "public IReadOnlyList<ProcessIdentity> Identities { get; }",
        "public bool Complete => _targets.Complete;",
        "internal ScriptTaskProcess.CleanupTargets Kernel => _targets;",
        "public CleanupTargets(IEnumerable<ProcessIdentity> identities, bool complete) "
        "{ _targets = new ScriptTaskProcess.CleanupTargets("
        "identities.Select(id => (ScriptTaskProcess.ProcessIdentity)id), complete); "
        "Identities = Array.AsReadOnly(_targets.Identities.Select(id => (ProcessIdentity)id).ToArray()); }",
        "internal CleanupTargets(ScriptTaskProcess.CleanupTargets targets) "
        "{ _targets = targets; Identities = Array.AsReadOnly("
        "_targets.Identities.Select(id => (ProcessIdentity)id).ToArray()); }",
    ),
    "TaskProcessTracker": (
        "private readonly ScriptTaskProcess.TaskProcessTracker _inner;",
        "public TaskProcessTracker(IEnumerable<int> before, bool complete, long launchedAt, uint sessionId) "
        "=> _inner = new ScriptTaskProcess.TaskProcessTracker(before, complete, launchedAt, sessionId);",
        "public bool Register(ProcessIdentity root) => _inner.Register(root);",
        "public bool Observe(ProcessIdentity child, ProcessIdentity parent) => _inner.Observe(child, parent);",
        "public bool Owns(int pid) => _inner.Owns(pid);",
        "public bool Owns(ProcessIdentity id) => _inner.Owns(id);",
        "public uint SessionId => _inner.SessionId;",
        "public int Depth(ProcessIdentity id) => _inner.Depth(id);",
        "public IEnumerable<ProcessIdentity> Owned => _inner.Owned.Select(id => (ProcessIdentity)id);",
        "public CleanupTargets Snapshot(Func<ProcessIdentity, bool> matches, bool includeRoot, bool complete) "
        "=> new(_inner.Snapshot(id => matches(id), includeRoot, complete));",
    ),
    "TaskCleanupService": (
        "public static CleanupResult Stop(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive, "
        "Action<ProcessIdentity> terminate, string stage, string correlation) "
        "=> ScriptTaskProcess.TaskCleanupService.Stop(targets.Kernel, id => isAlive(id), id => terminate(id), "
        "stage, correlation);",
        "internal static bool VerifyEmpty(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive, "
        "string correlation) => ScriptTaskProcess.TaskCleanupService.VerifyEmpty("
        "targets.Kernel, id => isAlive(id), correlation);",
        "internal static bool IsCompleteEmpty(CleanupTargets targets) "
        "=> ScriptTaskProcess.TaskCleanupService.IsCompleteEmpty(targets.Kernel);",
    ),
    "PinnedProcesses": (
        "private readonly ScriptTaskProcess.PinnedProcesses _inner = new(correlation);",
        "public bool Complete => _inner.Complete;",
        "public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt) "
        "=> _inner.Track(item, observedAt) is { } id ? (ProcessIdentity)id : null;",
        "public bool? IsAlive(ProcessIdentity id) => _inner.IsAlive(id);",
        "public void RequestExit(ProcessIdentity id) => _inner.RequestExit(id);",
        "public void Terminate(ProcessIdentity id) => _inner.Terminate(id);",
        "public void Dispose() => _inner.Dispose();",
    ),
}
_KERNEL_METHODS = {
    "TaskCleanupService": (
        "public static CleanupResult Stop(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive, "
        "Action<ProcessIdentity> terminate, string stage, string correlation)",
        "internal static bool VerifyEmpty(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive, "
        "string correlation)",
        "internal static bool IsCompleteEmpty(CleanupTargets targets)",
    ),
    "TaskProcessTracker": (
        "public bool Register(ProcessIdentity root)",
        "public bool Observe(ProcessIdentity child, ProcessIdentity parent)",
        "public bool Owns(int pid)",
        "public bool Owns(ProcessIdentity id)",
        "public int Depth(ProcessIdentity id)",
        "public CleanupTargets Snapshot(Func<ProcessIdentity, bool> matches, bool includeRoot, bool complete)",
    ),
    "PinnedProcesses": (
        "public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt)",
        "public bool? IsAlive(ProcessIdentity id)",
        "public void RequestExit(ProcessIdentity id)",
        "public void Terminate(ProcessIdentity id)",
        "public void Dispose()",
    ),
}
_KERNEL_HELPERS = {
    "TaskProcessTracker": (
        "private bool Eligible(ProcessIdentity id)",
    ),
    "PinnedProcesses": (
        "private void ReportQueryFailure(int pid, string stage, Exception error)",
        "private void EndQueryFailure(int pid, bool recovered)",
    ),
}
_KNOWN_TYPE_NAMES = frozenset(
    set(_CLEANUP_TYPES) | {"ScriptTaskProcess", "CleanupResult", "ProcessSnapshotEntry"}
)
_KNOWN_NAMESPACE_SEGMENTS = frozenset({"Yomori", "Services", "Scripting", "ScriptRunner"})
_ALLOWED_CLEANUP_USERS = {
    ("ScriptRunner", "TerminateTrackedProcesses"),
    ("ScriptRunner", "CaptureStopTargets"),
    ("ScriptRunner", "CleanupProcessesForTasks"),
    ("ScriptRunner", "ReportCleanupResult"),
    ("ScriptRunner", "IsSameTaskSessionCandidate"),
    ("ScriptRunner", "IsManualStopTarget"),
    ("ScriptRunner", "AreTaskEvidenceTargetsAccounted"),
    ("ScriptRunner", "ResolveWindowTargetEvidence"),
    ("ScopedSubtask", "Terminate"),
    ("SystemTaskProcessScopeAccess", "Track"),
    ("SystemTaskProcessScopeAccess", "IsAlive"),
    ("SystemTaskProcessScopeAccess", "Terminate"),
    ("TaskProcessScope", "RegisterLaunch"),
    ("TaskProcessScope", "Observe"),
    ("TaskProcessScope", "Scan"),
    ("TaskProcessScope", "AccountedFor"),
    ("TaskProcessScope", "Stop"),
}
_RAW_CLEANUP_TOKENS = {
    "_owned", "_queryFailures", "_root", "_before", "_pins",
    "WaitForExit", "DangerousGetHandle", "GetProcessTimes",
    "QueryFullProcessImageNameW", "Kill", "TerminateProcessName",
    "TerminateProcessTree", "TerminatePidTree", "entireProcessTree",
}
_KERNEL_PROCESS_TOKENS = {
    "Process", "ProcessHelper", "NativeMethods", "GetProcessById", "GetProcesses",
    "HasExited", "WaitForExit", "DangerousGetHandle", "GetProcessTimes",
    "QueryFullProcessImageNameW", "Kill", "TerminateProcessName",
    "TerminateProcessTree", "TerminatePidTree", "entireProcessTree",
}
_KERNEL_METHOD_PROCESS_TOKENS = {
    ("PinnedProcesses", "Track"): {
        "Process", "NativeMethods", "GetProcessById", "DangerousGetHandle",
        "GetProcessTimes", "QueryFullProcessImageNameW",
    },
    ("PinnedProcesses", "IsAlive"): {"Process", "HasExited"},
    ("PinnedProcesses", "RequestExit"): {"Process", "HasExited", "Kill"},
    ("PinnedProcesses", "Terminate"): {"Process", "WaitForExit"},
    ("PinnedProcesses", "Dispose"): {"Process"},
}
# Pin individual process-affecting operations, not every member name. A
# second operation inside an otherwise approved method is still a regression.
_PROCESS_EFFECTS = frozenset({
    "GetProcessById", "DangerousGetHandle", "GetProcessTimes",
    "ProcessIdToSessionId", "QueryFullProcessImageNameW", "Kill", "WaitForExit",
    "RequestExit", "terminate",
})
_PROCESS_EFFECT_CONTRACTS = {
    ("PinnedProcesses", "Track"): (
        "Process.GetProcessById(item.Pid)", "process.SafeHandle.DangerousGetHandle()",
        "NativeMethods.GetProcessTimes(handle, out var created, out _, out _, out _)",
        "NativeMethods.ProcessIdToSessionId((uint)item.Pid, out var session)",
        "NativeMethods.QueryFullProcessImageNameW(handle, 0, path, ref length)",
    ),
    ("PinnedProcesses", "RequestExit"): ("pin.Process.Kill()",),
    ("PinnedProcesses", "Terminate"): ("RequestExit(id)", "_pins[id.Pid].Process.WaitForExit(2000)"),
    ("TaskCleanupService", "Stop"): ("terminate(id)",),
}
_CLEANUP_MEMBER = namedtuple(
    "CleanupMember", "kind name header params body body_kind canonical"
)


def source(path):
    text = path.read_text(encoding="utf-8-sig")
    if path.suffix == ".cs":
        return mask_csharp(text, keep_interpolations=path in {RUNNER, PROCESS, SUBTASK, STEP, TIMEOUT, EXIT_CLEANUP, MANUAL_STOP})
    # Rust strings can continue across a backslash-newline. Leave lifetimes intact.
    return re.sub(r'''//[^\n]*|/\*.*?\*/|'(?:\\.|[^'\\])'|"(?:\\.|[^"\\])*"''', ' ', text, flags=re.S)


def block(code, start, *, compact=True):
    opening = code.index("{", start)
    closing = matching_delimiter(code, opening, "{", "}")
    if closing < 0:
        raise AssertionError("Unbalanced source block")
    body = code[opening + 1:closing]
    return "".join(body.split()) if compact else body


def method(code, name):
    prefix = r"(?:(?:public|private|internal) +[\w<>?. ]+|(?:pub(?:\(crate\))? +)?fn)"
    matches = list(re.finditer(rf"(?m)^[ \t]*{prefix} +{name}\s*\(", code))
    if len(matches) != 1:
        raise AssertionError(f"Expected one declaration of {name}, found {len(matches)}")
    return block(code, matches[0].end())


def branch(code, guard):
    marker = "if" + "".join(guard.split()) + "{"
    if marker not in code:
        raise AssertionError(f"Missing guard: {guard}")
    return block(code, code.index(marker) + len(marker) - 1)


def ordered(code, *steps):
    """Require statements in one method or branch, ignoring whitespace."""
    for step in steps:
        _, found, code = code.partition("".join(step.split()))
        if not found:
            raise AssertionError(f"Missing or out of order: {step}")


def _tokens(text):
    return tuple(_CS_TOKEN.findall(text))


def _normalize_tokens(tokens):
    stripped = []
    index = 0
    while index < len(tokens):
        if tokens[index:index + 2] == ("this", "."):
            index += 2
            continue
        if tokens[index:index + 2] == ("global", "::"):
            index += 2
            continue
        stripped.append(tokens[index])
        index += 1
    result = []
    for token in stripped:
        if token in _KNOWN_TYPE_NAMES:
            while (
                len(result) >= 2
                and result[-1] == "."
                and result[-2] in _KNOWN_NAMESPACE_SEGMENTS
            ):
                result.pop()
                result.pop()
        result.append(token)
    return tuple(result)


_LAMBDA_KEYWORDS = frozenset({
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char",
    "checked", "class", "const", "continue", "decimal", "default", "delegate",
    "do", "double", "else", "enum", "event", "explicit", "extern", "false",
    "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit",
    "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
    "new", "null", "object", "operator", "out", "override", "params", "private",
    "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
    "short", "sizeof", "stackalloc", "static", "string", "struct", "switch",
    "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
    "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
})
_LAMBDA_START_TOKENS = frozenset({
    None, "(", ",", "=>", "?", ":", "??", "&&", "||", "=", "+", "-", "*", "/",
    "%", "!", "~", "{", ";", "return", "await", "yield", "throw", "async",
})
_CALL_PARAM_CACHE = None


def _pure_scalar_helper(member):
    """A new private, side-effect-free scalar formula need not be named in the guard."""
    scalar = {"bool", "int", "long", "uint", "ulong"}
    h = member.header
    if (member.body_kind != "expr" or h[:2] != ("private", "static") or len(h) < 6
            or h[2] not in scalar or h[4] != "(" or h[-1] != ")"):
        return False
    params = member.params
    names = set()
    while params:
        if len(params) < 2 or params[0] not in scalar or not params[1].isidentifier():
            return False
        names.add(params[1])
        params = params[2:]
        if params:
            if params[0] != "," or len(params) == 1:
                return False
            params = params[1:]
    pure = {"true", "false", "(", ")", "!", "&&", "||", "==", "!=", ">", "<", ">=", "<="}
    return bool(member.body) and all(t in names or t in pure or t.isdecimal() for t in member.body)


def _signature_param_names(signature):
    opening = signature.index("(")
    closing = signature.rindex(")")
    inner = signature[opening + 1:closing]
    parts = []
    start = 0
    depth = 0
    for index, char in enumerate(inner):
        if char in "(<[":
            depth += 1
        elif char in ")>]":
            depth -= 1
        elif char == "," and depth == 0:
            parts.append(inner[start:index])
            start = index + 1
    parts.append(inner[start:])
    params = []
    for part in parts:
        part = part.strip()
        if not part:
            continue
        depth = 0
        for index, char in enumerate(part):
            if char in "(<[":
                depth += 1
            elif char in ")>]":
                depth -= 1
            elif char == "=" and depth == 0 and not part.startswith("==", index):
                part = part[:index].strip()
                break
        names = re.findall(r"[A-Za-z_]\w*", part)
        if names:
            params.append(names[-1])
    return tuple(params)


def _known_call_params():
    global _CALL_PARAM_CACHE
    if _CALL_PARAM_CACHE is not None:
        return _CALL_PARAM_CACHE
    table = {}

    def add(name, params):
        entries = table.setdefault(name, [])
        if params not in entries:
            entries.append(params)

    for signatures in _KERNEL_METHODS.values():
        for signature in signatures:
            match = re.search(r"([A-Za-z_]\w*)\s*\(", signature)
            add(match.group(1), _signature_param_names(signature))
    for name, header in _KERNEL_HEADERS.items():
        if "(" in header:
            add(name, _signature_param_names(header))
    add("CleanupTargets", ("targets",))
    add("CleanupResult", ("Confirmed", "Stage", "Correlation"))
    _CALL_PARAM_CACHE = table
    return table


def _tokens_match_delimiter(tokens, start, opening, closing):
    depth = 0
    for index in range(start, len(tokens)):
        if tokens[index] == opening:
            depth += 1
        elif tokens[index] == closing:
            depth -= 1
            if depth == 0:
                return index
    return -1


def _split_call_arguments(tokens):
    arguments = []
    start = 0
    depth = 0
    for index, token in enumerate(tokens):
        if token in ("(", "[", "{"):
            depth += 1
        elif token in (")", "]", "}"):
            depth -= 1
        elif token == "," and depth == 0:
            arguments.append(tokens[start:index])
            start = index + 1
    arguments.append(tokens[start:])
    return arguments


def _reassemble_call(callee, arguments):
    result = [callee, "("]
    for position, argument in enumerate(arguments):
        if position:
            result.append(",")
        result.extend(argument)
    result.append(")")
    return result


def _normalize_call_arguments(tokens):
    table = _known_call_params()
    result = []
    index = 0
    length = len(tokens)
    while index < length:
        token = tokens[index]
        callee = None
        paren_index = -1
        if token == "new" and index + 1 < length and tokens[index + 1] == "(":
            callee = "new"
            paren_index = index + 1
        elif (
            re.fullmatch(r"[A-Za-z_]\w*", token)
            and token not in _LAMBDA_KEYWORDS
            and index + 1 < length
            and tokens[index + 1] == "("
        ):
            callee = token
            paren_index = index + 1
        if callee is None:
            result.append(token)
            index += 1
            continue
        closing = _tokens_match_delimiter(tokens, paren_index, "(", ")")
        if closing < 0:
            result.append(token)
            index += 1
            continue
        inner = tokens[paren_index + 1:closing]
        raw_arguments = _split_call_arguments(inner) if inner else []
        arguments = [_normalize_call_arguments(argument) for argument in raw_arguments]
        if callee != "new" and callee not in table:
            result.extend(_reassemble_call(token, arguments))
            index = closing + 1
            continue
        parsed = []
        for argument in arguments:
            if (
                len(argument) >= 2
                and re.fullmatch(r"[A-Za-z_]\w*", argument[0])
                and argument[1] == ":"
            ):
                parsed.append((argument[0], argument[2:]))
            else:
                parsed.append((None, argument))
        ordered = None
        if callee in table and all(value for _, value in parsed):
            for params in table[callee]:
                if len(params) != len(parsed):
                    continue
                slots = {}
                next_position = 0
                valid = True
                for name, value in parsed:
                    if name is None:
                        position = next_position
                        next_position += 1
                    elif name in params:
                        position = params.index(name)
                    else:
                        valid = False
                        break
                    if position in slots:
                        valid = False
                        break
                    slots[position] = value
                if valid and len(slots) == len(params):
                    ordered = [slots[position] for position in range(len(params))]
                    break
        if ordered is None:
            ordered = []
            known_params = (
                set().union(*(set(params) for params in table.get(callee, ())))
                if callee in table
                else set()
            )
            for name, value in parsed:
                argument = []
                if name is not None and callee != "new" and name not in known_params:
                    argument.extend([name, ":"])
                argument.extend(value)
                ordered.append(argument)
        result.extend(_reassemble_call(token, ordered))
        index = closing + 1
    return result


def _single_lambda_statement(tokens):
    if not tokens or tokens[-1] != ";":
        return None
    statement = tokens[:-1]
    if not statement:
        return None
    depth = 0
    for token in statement:
        if token in ("(", "[", "{"):
            depth += 1
        elif token in (")", "]", "}"):
            depth -= 1
        elif token == ";" and depth == 0:
            return None
    if statement[0] == "return":
        statement = statement[1:]
        if not statement:
            return None
    elif statement[0] in _CONTROL_WORDS:
        return None
    if (
        len(statement) >= 2
        and re.fullmatch(r"[A-Za-z_]\w*", statement[0])
        and re.fullmatch(r"[A-Za-z_]\w*", statement[1])
    ):
        return None
    return statement


def _lambda_params_at(tokens, index, previous):
    token = tokens[index]
    if token == "(":
        closing = _tokens_match_delimiter(tokens, index, "(", ")")
        if closing >= 0 and closing + 1 < len(tokens) and tokens[closing + 1] == "=>":
            if previous not in _LAMBDA_START_TOKENS:
                return None
            inner = tokens[index + 1:closing]
            if not inner:
                return [], closing + 2
            parts = []
            start = 0
            depth = 0
            for position, item in enumerate(inner):
                if item in ("(", "[", "{"):
                    depth += 1
                elif item in (")", "]", "}"):
                    depth -= 1
                elif item == "," and depth == 0:
                    parts.append(inner[start:position])
                    start = position + 1
            parts.append(inner[start:])
            params = []
            for part in parts:
                if (
                    len(part) == 1
                    and re.fullmatch(r"[A-Za-z_]\w*", part[0])
                    and part[0] not in _LAMBDA_KEYWORDS
                ):
                    params.append(part[0])
                else:
                    return None
            return params, closing + 2
        return None
    if (
        re.fullmatch(r"[A-Za-z_]\w*", token)
        and token not in _LAMBDA_KEYWORDS
        and index + 1 < len(tokens)
        and tokens[index + 1] == "=>"
        and previous in _LAMBDA_START_TOKENS
    ):
        return [token], index + 2
    return None


def _lambda_body_extent(tokens, start):
    if start < len(tokens) and tokens[start] == "{":
        closing = _tokens_match_delimiter(tokens, start, "{", "}")
        if closing < 0:
            return len(tokens), tokens[start + 1:], True
        return closing + 1, tokens[start + 1:closing], True
    depth = 0
    index = start
    while index < len(tokens):
        token = tokens[index]
        if token in ("(", "[", "{"):
            depth += 1
        elif token in (")", "]", "}"):
            if depth == 0:
                return index, tokens[start:index], False
            depth -= 1
        elif token in (",", ";") and depth == 0:
            return index, tokens[start:index], False
        index += 1
    return len(tokens), tokens[start:], False


def _normalize_lambdas_scoped(tokens, environment, counter):
    result = []
    brace_stack = []
    pending_switch = False
    index = 0
    length = len(tokens)
    while index < length:
        token = tokens[index]
        previous = tokens[index - 1] if index > 0 else None
        switch_arm = (
            bool(brace_stack)
            and brace_stack[-1] == "switch"
            and previous in ("{", ",")
        )
        lambda_info = None if switch_arm else _lambda_params_at(tokens, index, previous)
        if lambda_info is not None:
            params, body_start = lambda_info
            body_end, body_tokens, block = _lambda_body_extent(tokens, body_start)
            lambda_environment = dict(environment)
            lambda_id = counter[0]
            counter[0] += 1
            for position, param in enumerate(params):
                lambda_environment[param] = f"\x00lambda{lambda_id}_{position}"
            if block:
                simplified = _single_lambda_statement(body_tokens)
                if simplified is not None:
                    result.extend(
                        _normalize_lambdas_scoped(simplified, lambda_environment, counter)
                    )
                    index = body_end
                    continue
                result.append("{")
                result.extend(
                    _normalize_lambdas_scoped(body_tokens, lambda_environment, counter)
                )
                result.append("}")
                index = body_end
                continue
            result.extend(
                _normalize_lambdas_scoped(body_tokens, lambda_environment, counter)
            )
            index = body_end
            continue
        if (
            re.fullmatch(r"[A-Za-z_]\w*", token)
            and previous not in (".", "?.", "::")
            and token in environment
        ):
            result.append(environment[token])
        else:
            result.append(token)
        if token == "switch":
            pending_switch = True
        elif token == "{":
            brace_stack.append("switch" if pending_switch else "block")
            pending_switch = False
        elif token == "}":
            if brace_stack:
                brace_stack.pop()
        index += 1
    return result


def _normalize_expression_tokens(tokens):
    normalized = _normalize_tokens(tokens)
    normalized = _normalize_call_arguments(normalized)
    normalized = _normalize_lambdas_scoped(normalized, {}, [0])
    return tuple(normalized)


def _strip_outer_parens(tokens):
    while len(tokens) >= 2 and tokens[0] == "(":
        depth = 0
        closing = -1
        for index, token in enumerate(tokens):
            if token == "(":
                depth += 1
            elif token == ")":
                depth -= 1
                if depth == 0:
                    closing = index
                    break
        if closing != len(tokens) - 1:
            break
        tokens = tokens[1:-1]
    return tuple(tokens)


def _normalized_expr(text):
    return _strip_outer_parens(_normalize_expression_tokens(_tokens(text)))


def _canonical_header(text):
    return _normalize_tokens(_tokens(text))


def _type_records(code):
    records = []
    for match in _TYPE_DECL.finditer(code):
        paren = bracket = 0
        cursor = match.end()
        while cursor < len(code):
            char = code[cursor]
            if char == "(":
                paren += 1
            elif char == ")":
                paren = max(0, paren - 1)
            elif char == "[":
                bracket += 1
            elif char == "]":
                bracket = max(0, bracket - 1)
            elif paren == 0 and bracket == 0 and char in "{;":
                break
            cursor += 1
        if cursor >= len(code):
            raise AssertionError(f"Unterminated type declaration: {match.group('name')}")
        header = code[match.start():cursor]
        if code[cursor] == ";":
            body = ""
        else:
            closing = matching_delimiter(code, cursor, "{", "}")
            if closing < 0:
                raise AssertionError(f"Unbalanced type body: {match.group('name')}")
            body = code[cursor + 1:closing]
        records.append({
            "kind": " ".join(match.group("kind").split()),
            "name": match.group("name"),
            "header": header,
            "body": body,
        })
    return records


def _split_members(body):
    members = []
    start = 0
    index = 0
    paren = bracket = brace = 0
    expression = False
    while index < len(body):
        char = body[index]
        if char == "(":
            paren += 1
        elif char == ")":
            paren = max(0, paren - 1)
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket = max(0, bracket - 1)
        elif char == "{":
            if not expression and paren == 0 and bracket == 0 and brace == 0:
                closing = matching_delimiter(body, index, "{", "}")
                if closing < 0:
                    raise AssertionError("Unbalanced member block")
                cursor = closing + 1
                while cursor < len(body) and body[cursor].isspace():
                    cursor += 1
                if cursor < len(body) and body[cursor] == "=":
                    expression = True
                    index = closing + 1
                    continue
                end = cursor + 1 if cursor < len(body) and body[cursor] == ";" else closing + 1
                member = body[start:end].strip()
                if member:
                    members.append(member)
                start = end
                index = end
                expression = False
                continue
            brace += 1
        elif char == "}":
            brace = max(0, brace - 1)
        elif char == ";" and paren == 0 and bracket == 0 and brace == 0:
            member = body[start:index + 1].strip()
            if member:
                members.append(member)
            start = index + 1
            expression = False
        elif not expression and paren == 0 and bracket == 0 and brace == 0:
            if body.startswith("=>", index):
                expression = True
                index += 2
                continue
            if char == "=" and not body.startswith("==", index):
                expression = True
                index += 1
                continue
        index += 1
    tail = body[start:].strip()
    if tail:
        members.append(tail)
    return members


def _identifier_before(header, position):
    cursor = position - 1
    while cursor >= 0 and header[cursor].isspace():
        cursor -= 1
    if cursor >= 0 and header[cursor] == ">":
        depth = 0
        while cursor >= 0:
            if header[cursor] == ">":
                depth += 1
            elif header[cursor] == "<":
                depth -= 1
                if depth == 0:
                    cursor -= 1
                    break
            cursor -= 1
        while cursor >= 0 and header[cursor].isspace():
            cursor -= 1
    end = cursor + 1
    while cursor >= 0 and (header[cursor].isalnum() or header[cursor] == "_"):
        cursor -= 1
    return header[cursor + 1:end]


def _method_params(header):
    paren = bracket = 0
    index = 0
    while index < len(header):
        char = header[index]
        if char == "(" and paren == 0 and bracket == 0:
            closing = matching_delimiter(header, index, "(", ")")
            if closing < 0:
                raise AssertionError("Unbalanced method parameters")
            name = _identifier_before(header, index)
            if name and name not in _NON_METHOD_NAMES:
                return (
                    name,
                    _normalize_tokens(_tokens(header)),
                    _normalized_expr(header[index + 1:closing]),
                )
            index = closing + 1
            continue
        if char == "(":
            paren += 1
        elif char == ")":
            paren = max(0, paren - 1)
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket = max(0, bracket - 1)
        index += 1
    return None


def _method_return_kind(header_tokens, name):
    first_paren = header_tokens.index("(")
    candidates = [index for index in range(first_paren) if header_tokens[index] == name]
    if not candidates:
        return "value"
    prefix = header_tokens[:candidates[-1]]
    if all(token in _MODIFIER_TOKENS for token in prefix):
        return "constructor"
    if prefix and prefix[-1] == "void":
        return "void"
    return "value"


def _member_marker(text):
    paren = bracket = 0
    index = 0
    while index < len(text):
        char = text[index]
        if char == "(":
            paren += 1
        elif char == ")":
            paren = max(0, paren - 1)
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket = max(0, bracket - 1)
        elif paren == 0 and bracket == 0:
            if char in "{;":
                return char, index
            if text.startswith("=>", index):
                return "=>", index
            if char == "=" and not text.startswith("==", index):
                return "=", index
        index += 1
    return None, len(text)


def _single_statement_expression(block):
    text = block.strip()
    paren = bracket = brace = 0
    semicolon = -1
    for index, char in enumerate(text):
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
            brace = max(0, brace - 1)
        elif char == ";" and paren == 0 and bracket == 0 and brace == 0:
            semicolon = index
            break
    if semicolon < 0 or text[semicolon + 1:].strip():
        return None
    tokens = _normalize_expression_tokens(_tokens(text[:semicolon]))
    if not tokens:
        return None
    if tokens[0] == "return":
        return True, _strip_outer_parens(tokens[1:])
    elif tokens[0] in _CONTROL_WORDS:
        return None
    return False, _strip_outer_parens(tokens)


def _parse_member(member):
    text = member.strip()
    if not text:
        return None
    if _TYPE_MEMBER.match(text):
        return _CLEANUP_MEMBER(
            "type", "", (), (), (), "", ("other", _normalize_tokens(_tokens(text)))
        )
    marker, position = _member_marker(text)
    if marker not in ("{", "=>"):
        tokens = _normalize_expression_tokens(_tokens(text))
        kind = "field" if "=" in tokens or tokens[-1:] == (";",) else "property"
        return _CLEANUP_MEMBER(kind, "", (), (), tokens, "", ("other", tokens))
    header = text[:position]
    params = _method_params(header)
    if marker == "{":
        closing = matching_delimiter(text, position, "{", "}")
        if closing < 0:
            raise AssertionError("Unbalanced member body")
        if params is None:
            tokens = _normalize_tokens(_tokens(text))
            return _CLEANUP_MEMBER("property", "", (), (), tokens, "block", ("other", tokens))
        name, header_tokens, param_tokens = params
        single = _single_statement_expression(text[position + 1:closing])
        if single is not None:
            has_return, expression = single
            returns_value = _method_return_kind(header_tokens, name) == "value"
            if has_return == returns_value:
                form = "forward" if returns_value else "forward-void"
                return _CLEANUP_MEMBER(
                    "method", name, header_tokens, param_tokens, expression, "expr",
                    (form, header_tokens, expression),
                )
        body_tokens = _normalize_expression_tokens(_tokens(text[position + 1:closing]))
        return _CLEANUP_MEMBER(
            "method", name, header_tokens, param_tokens, body_tokens, "block",
            ("block", header_tokens, body_tokens),
        )
    rest = text[position + 2:].strip()
    if rest.endswith(";"):
        rest = rest[:-1]
    if params is None:
        tokens = _normalize_expression_tokens(_tokens(text))
        return _CLEANUP_MEMBER("property", "", (), (), tokens, "expr", ("other", tokens))
    name, header_tokens, param_tokens = params
    expression = _normalized_expr(rest)
    returns_value = _method_return_kind(header_tokens, name) == "value"
    return _CLEANUP_MEMBER(
        "method", name, header_tokens, param_tokens, expression, "expr",
        ("forward" if returns_value else "forward-void", header_tokens, expression),
    )


def _parsed_members(type_record):
    return [parsed for parsed in (_parse_member(item) for item in _split_members(type_record["body"])) if parsed]


def _single_type(code, name, label):
    matches = [record for record in _type_records(code) if record["name"] == name]
    if len(matches) != 1:
        raise AssertionError(f"{label}: expected one {name}, found {len(matches)}")
    return matches[0]


def _method_members(record, name):
    return [
        member for member in _parsed_members(record)
        if member.kind == "method" and member.name == name
    ]


def _method_body_text(member):
    return " ".join(member.body)


def _member_counts(record, snippets=None):
    if snippets is None:
        members = _parsed_members(record)
    else:
        members = [_parse_member(item) for item in snippets]
    return Counter(member.canonical for member in members)


def _canonical_counts(snippets):
    parsed = [_parse_member(item) for item in snippets]
    return Counter(item.canonical for item in parsed)


def _local_tag(element):
    return element.tag.rsplit("}", 1)[-1]


def _condition_state(condition):
    if condition is None:
        return "true"
    text = condition.strip()
    if not text:
        return "true"
    # Evaluate only literal property-free MSBuild conditions. Values/functions we
    # cannot prove keep both branches possible; never ask MSBuild to execute.
    atom = r"""(?:'[^']*'|"[^"]*"|[A-Za-z0-9_.-]+)"""
    lexer = re.compile(rf"{atom}|==|!=|[()!]", re.I)
    tokens = []
    pos = 0
    while pos < len(text):
        if text[pos].isspace():
            pos += 1
            continue
        hit = lexer.match(text, pos)
        if not hit:
            return "conditional"
        tokens.append(hit[0])
        pos = hit.end()
    pos = 0

    def take(token):
        nonlocal pos
        if pos < len(tokens) and tokens[pos].casefold() == token:
            pos += 1
            return True
        return False

    def value():
        nonlocal pos
        if pos == len(tokens) or not re.fullmatch(atom, tokens[pos]):
            raise ValueError
        v = tokens[pos]
        pos += 1
        v = v[1:-1] if v.startswith(("'", '"')) else v
        return None if any(mark in v for mark in ("$(", "@(", "%(", "%")) else v.casefold()

    def primary():
        if take("!"):
            flag = primary()
            return None if flag is None else not flag
        if take("("):
            flag = expression()
            if not take(")"):
                raise ValueError
            return flag
        left = value()
        if pos < len(tokens) and tokens[pos] in {"==", "!="}:
            equal = take("==")
            if not equal:
                take("!=")
            right = value()
            if left is None or right is None:
                return None
            if left != right and any(re.match(r"[0-9]", v) for v in (left, right)):
                return None  # Different numeric/version spellings need real MSBuild.
            return (left == right) == equal
        return {"true": True, "on": True, "yes": True, "false": False,
                "off": False, "no": False}.get(left)

    def conjunction():
        flag = primary()
        while take("and"):
            rhs = primary()
            flag = False if False in (flag, rhs) else True if flag is rhs is True else None
        return flag

    def expression():
        flag = conjunction()
        while take("or"):
            rhs = conjunction()
            flag = True if True in (flag, rhs) else False if flag is rhs is False else None
        return flag

    try:
        result = expression()
    except (ValueError, RecursionError):
        return "conditional"
    return {True: "true", False: "false", None: "conditional"}[result] if pos == len(tokens) else "conditional"


def _element_condition_state(element, parents):
    state = "true"
    node = element
    while node is not None:
        if _local_tag(node) in {"Choose", "When", "Otherwise", "Target"}:
            # Order of branches or execution targets is not proved by this static check.
            state = "conditional"
        condition = node.attrib.get("Condition")
        if condition is not None:
            node_state = _condition_state(condition)
            if node_state == "false":
                return "false"
            if node_state == "conditional":
                state = "conditional"
        node = parents.get(node)
    return state


def _expand_project_path(raw, project):
    def replace(match):
        name = match.group(1).strip().lower()
        if name == "msbuildprojectdirectory":
            return str(project.parent)
        if name == "msbuildthisfiledirectory":
            return str(project.parent) + os.sep
        return match.group(0)

    return re.sub(r"\$\(([^)]+)\)", replace, raw)


def _path_key(path):
    return os.path.normcase(os.path.abspath(str(path.resolve())))


def _resolve_compile_spec(project, raw, target):
    expanded = _expand_project_path(raw.strip(), project)
    unresolved = "$(" in expanded
    if unresolved:
        pattern_text = re.sub(r"\$\([^)]*\)", "*", expanded).replace("\\", "/")
        pattern = Path(project.parent / pattern_text)
        pattern_key = os.path.normcase(os.path.abspath(str(pattern)))
        return fnmatch.fnmatch(_path_key(target), pattern_key), True, True
    normalized = expanded.replace("\\", "/")
    pattern = Path(project.parent / normalized)
    if "*" in normalized or "?" in normalized:
        matched = {
            _path_key(Path(item))
            for item in glob.glob(str(pattern), recursive=True)
        }
        return _path_key(target) in matched, True, False
    return _path_key(pattern) == _path_key(target), False, False


def _compile_link_metadata(element, parents):
    link = element.attrib.get("Link")
    if link and link.strip():
        return link.strip()
    for child in element:
        if _local_tag(child) == "Link" and (child.text or "").strip():
            if _element_condition_state(child, parents) == "true":
                return child.text.strip()
    return ""


def _project_compile_inventory(project, target):
    root = ET.fromstring(project.read_text(encoding="utf-8-sig"))
    parents = {}
    for parent in root.iter():
        for child in parent:
            parents[child] = parent
    defaults = {"EnableDefaultItems": "true", "EnableDefaultCompileItems": "true"}
    for element in root.iter():
        name = _local_tag(element)
        if name not in defaults:
            continue
        state = _element_condition_state(element, parents)
        value = (element.text or "").strip().lower()
        flag = value if value in {"true", "false"} else "conditional"
        if state == "true":
            defaults[name] = flag
        elif state == "conditional" and flag != defaults[name]:
            defaults[name] = "conditional"
    default_state = ("false" if "false" in defaults.values() else
                     "conditional" if "conditional" in defaults.values() else "true")
    entries = []
    resolved_target = target.resolve()
    project_directory = project.parent.resolve()
    try:
        inside_project = resolved_target.is_relative_to(project_directory)
    except ValueError:
        inside_project = False
    if inside_project and not any(part in {"bin", "obj"} for part in resolved_target.parts):
        if default_state == "true":
            entries.append({
                "guaranteed": True, "glob": False, "link": "", "raw": "<default>",
            })
        elif default_state == "conditional":
            entries.append({
                "guaranteed": False, "glob": False, "link": "", "raw": "<default>",
            })
    for element in root.iter():
        if _local_tag(element) != "Compile":
            continue
        state = _element_condition_state(element, parents)
        if state == "false":
            continue
        excludes = [
            spec.strip()
            for spec in (element.attrib.get("Exclude") or "").split(";")
            if spec.strip()
        ]
        excludes_matching = [_resolve_compile_spec(project, spec, target) for spec in excludes]
        excluded = any(hit and not unknown for hit, _, unknown in excludes_matching)
        maybe_excluded = any(hit and unknown for hit, _, unknown in excludes_matching)
        include_specs = [
            spec.strip()
            for spec in (element.attrib.get("Include") or "").split(";")
            if spec.strip()
        ]
        for spec in include_specs:
            if excluded:
                continue
            matched, is_glob, uncertain = _resolve_compile_spec(project, spec, target)
            if not matched:
                continue
            entries.append({
                "guaranteed": state == "true" and not uncertain and not maybe_excluded,
                "glob": is_glob,
                "link": _compile_link_metadata(element, parents),
                "raw": spec,
            })
        remove_specs = [
            spec.strip()
            for spec in (element.attrib.get("Remove") or "").split(";")
            if spec.strip()
        ]
        removals = [_resolve_compile_spec(project, spec, target) for spec in remove_specs]
        if any(hit for hit, _, _ in removals):
            if state == "true" and any(hit and not unknown for hit, _, unknown in removals):
                entries.clear()
            else:
                for entry in entries:
                    entry["guaranteed"] = False
    return {
        "enable_default": default_state,
        "entries": entries,
        "guaranteed": sum(1 for entry in entries if entry["guaranteed"]),
        "possible": len(entries),
    }


class MaskCsharpLiterals(unittest.TestCase):
    def test_comments_and_all_string_forms_mask_fake_code(self):
        fake = "internal sealed class ExtraCleanupKernel { public void Stop() { } }"
        sample = (
            "// " + fake + "\n"
            "/* " + fake + " */\n"
            'var regular = "' + fake + '";\n'
            'var escaped = "quote \\" ' + fake + '";\n'
            'var verbatim = @"' + fake + ' ""still string""";\n'
            'var interpolated = $"value={flag ? "Stop()" : @"Kill()"} tail";\n'
            'var nested = $"outer={flag ? $"{inner}" : "Stop()"}";\n'
            'var raw = """\n' + fake + '\n""";\n'
            'var rawInterpolated = $$"""\n'
            '{{ (flag ? "Stop()" : "Kill()") }}\n'
            '""";\n'
            'var utf8 = "' + fake + '"u8;\n'
            "internal sealed class RealKernel { }\n"
        )
        masked = mask_csharp(sample)
        self.assertEqual(len(masked), len(sample))
        self.assertEqual(
            [index for index, char in enumerate(masked) if char in "\r\n"],
            [index for index, char in enumerate(sample) if char in "\r\n"],
        )
        self.assertNotIn("ExtraCleanupKernel", masked)
        self.assertNotIn("Stop", masked)
        self.assertNotIn("Kill", masked)
        self.assertEqual(
            [record["name"] for record in _type_records(masked)],
            ["RealKernel"],
        )
        kept = mask_csharp(sample, keep_strings=True)
        self.assertIn("ExtraCleanupKernel", kept)
        self.assertNotIn("// " + fake, kept)
        self.assertNotIn("/* " + fake, kept)
        self.assertEqual(len(kept), len(sample))

    def test_interpolated_code_not_confused_with_text_or_formatter(self):
        for literal in (
            '$"text(Kill) {{literal}} {Probe():format(Kill)}"',
            '@$"text(Kill) {Probe():format(Kill)}"',
            '$"{($"inner {Probe()}"):format(Kill)}"',
            '$$"""text(Kill) {literal} {{{Probe():format(Kill)}}}"""',
        ):
            with self.subTest(literal=literal):
                code = mask_csharp(literal, keep_interpolations=True)
                self.assertEqual(len(code), len(literal))
                self.assertEqual(code.count("Probe()"), 1)
                self.assertNotIn("Kill", code)
                self.assertNotIn("literal", code)

    def test_fake_correct_code_inside_literals_is_not_parsed(self):
        declaration = (
            "internal readonly record struct ProcessIdentity("
            "int Pid, long Created, uint SessionId, string ImageName);"
        )
        forms = (
            '"' + declaration + '"',
            '@"' + declaration + '"',
            '"""\n' + declaration + '\n"""',
            '$"value={flag ? "x" : "y"}"',
            '$$"""\n{{ (flag ? "x" : "y") }}\n"""',
        )
        for literal in forms:
            with self.subTest(literal=literal[:12]):
                masked = mask_csharp("var fake = " + literal + ";\nreal();")
                self.assertNotIn("ProcessIdentity", masked)
                self.assertIn("real", masked)


class LocalScriptLifecycle(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runner = source(APP / "Services/ScriptRunner.cs")
        cls.process = source(PROCESS)

        for name in ("TaskProcessTracker", "TaskCleanupService", "PinnedProcesses"):
            setattr(cls, name, block(cls.process, cls.process.index("class " + name), compact=False))
        cls.TaskProcessScope = block(cls.runner, cls.runner.index("class TaskProcessScope"), compact=False)
        cls.subtask = source(SUBTASK)
        cls.steps = source(STEP)
        cls.timeout = source(TIMEOUT)
        cls.exit_cleanup = source(EXIT_CLEANUP)
        cls.manual_stop = source(MANUAL_STOP)
        cls.ScopedSubtask = block(cls.subtask, cls.subtask.index("class ScopedSubtask"), compact=False)
        cls.other_cleanup_declarations = []
        for path in sorted(APP.rglob("*.cs")):
            resolved = path.resolve()
            if resolved in {RUNNER.resolve(), PROCESS.resolve()}:
                continue
            if any(part in {"bin", "obj"} for part in resolved.parts):
                continue
            masked = source(path)
            names = tuple(sorted(
                name for name in (set(_CLEANUP_TYPES) | {"ScriptTaskProcess"})
                if re.search(rf"\b{re.escape(name)}\b", masked)
            ))
            if names:
                cls.other_cleanup_declarations.append((str(path), names))

    def test_automatic_tracking_takes_a_baseline_before_launch(self):
        ordered(method(self.runner, "RunOneTask"),
                "beforePids = CapturePidSnapshot(cleanupId, out var baselineComplete)",
                "new TaskProcessScope(beforePids, baselineComplete, cleanupId)", "RunOneTaskCore(",
                "scope, out scriptExited)", "catch (Exception error) when (scope.Started)",
                "step.Cleanup.Record(new CleanupResult(false,", "throw;")
        ordered(method(self.runner, "RunOneTaskCore"), "launchedAt = DateTime.UtcNow.ToFileTimeUtc()",
                "process = StartScript(", "TrackProcess(process)", "scope.Begin(process.Pid, launchedAt)",
                "started();", "scope.Follow(worker.Pid)", "scope.Observe()", "scope.Follow(owner.Pid)")
        begin = method(self.TaskProcessScope, "RegisterLaunch")
        ordered(begin, "var session = _access.CurrentSession()",
                "if (!baselineComplete || !before.Contains(Environment.ProcessId) || before.Contains(pid) ||",
                "session is null", "return;",
                "new TaskProcessTracker(before, baselineComplete, launchedAt, session.Value)", "_access.Track(",
                "if (root is null || !_tracker.Register(root.Value))", "_complete = false", "return;",
                "_scriptPid = pid", "Observe(force: true)")
        ordered(method(self.TaskProcessScope, "Follow"), "Observe(force: true)",
                "if (_tracker?.Owns(pid) == true) _scriptPid = pid; else _complete = false;")

    def test_derived_candidates_exclude_previous_pids_and_pin_identity(self):
        tracker = self.TaskProcessTracker
        ordered(method(tracker, "Register"), "if (_root.HasValue || !Eligible(root)) return false;",
                "_root = root", "_owned.Add(root.Pid, root)")
        ordered("".join(tracker.split()), "Eligible(ProcessIdentity id) => complete && launchedAt > 0 && _before.Count != 0",
                "id.Pid > 0 && !_before.Contains(id.Pid) && id.Created >= launchedAt && id.SessionId == sessionId",
                "!string.IsNullOrWhiteSpace(id.ImageName)")
        ordered(method(tracker, "Observe"), "if (!_owned.TryGetValue(parent.Pid, out var owner) || owner != parent ||",
                "!Eligible(child) || child.Created < parent.Created || _owned.ContainsKey(child.Pid)) return false;",
                "_owned.Add(child.Pid, child)")
        scan = method(self.TaskProcessScope, "Scan")
        ordered(scan, "observedAt = DateTime.UtcNow.ToFileTimeUtc()", "_access.Snapshot(out var complete)",
                "_complete &= complete && snapshot.Count != 0", "snapshot.ToLookup(item => item.ParentPid)",
                "new Queue<ProcessIdentity>(_tracker.Owned)", "children[parent.Pid]",
                "if (_tracker.Owns(item.Pid)) continue;", "if (before.Contains(item.Pid)) { _complete = false; continue; }",
                "_access.Track(item, observedAt)",
                "if (child is null || !_tracker.Observe(child.Value, parent))", "_complete = false", "parents.Enqueue(child.Value)")
        ordered(method(self.PinnedProcesses, "Track"), "Process.GetProcessById(item.Pid)", "process.SafeHandle.DangerousGetHandle()",
                "NativeMethods.GetProcessTimes(handle, out var created,", "NativeMethods.ProcessIdToSessionId((uint)item.Pid, out var session)",
                "NativeMethods.QueryFullProcessImageNameW(handle,", "created <= 0 || created > observedAt", "!string.Equals(item.Name, image,",
                "new ProcessIdentity(item.Pid, created, session, image)", "_pins.Add(item.Pid, (identity, process))", "process = null;",
                "finally", "Complete = false;", "return null;")

    def test_cleanup_hits_are_frozen_before_the_first_termination(self):
        ordered("".join(self.process.split()), "readonly record struct ProcessIdentity(int Pid, long Created, uint SessionId, string ImageName)",
                "class CleanupTargets(", "Array.AsReadOnly(identities.Distinct().ToArray())")
        ordered(method(self.TaskProcessTracker, "Snapshot"), "_owned.Values.Where(id => id == _root ? includeRoot : matches(id))",
                "new CleanupTargets(hits.OrderByDescending(Depth), complete && _root.HasValue)")
        stop = method(self.TaskCleanupService, "Stop")
        ordered(stop, "if (!targets.Complete || targets.Identities.Count == 0) return new CleanupResult(false, stage, correlation)",
                "foreach (var id in targets.Identities)", "var alive = isAlive(id)", "if (!alive.HasValue) complete = false;",
                "if (alive is true) terminate(id)", "catch (Exception error)", "complete = false;",
                "var empty = VerifyEmpty(targets, isAlive, correlation)", "return new CleanupResult(complete && empty, stage, correlation)")
        self.assertEqual(stop.count("terminate("), 1)
        ordered(method(self.TaskCleanupService, "VerifyEmpty"), "targets.Complete && targets.Identities.Count > 0",
                "foreach (var id in targets.Identities)", "if (isAlive(id) is false) continue;", "empty = false;",
                "catch (Exception error)", "empty = false;", "return empty;")
        ordered(method(self.PinnedProcesses, "IsAlive"), "pin.Id != id) return null;", "return !pin.Process.HasExited;")
        ordered(method(self.PinnedProcesses, "RequestExit"), "var pin = _pins[id.Pid]", "pin.Id != id || id.Pid == Environment.ProcessId",
                "throw", "if (pin.Process.HasExited) return;", "pin.Process.Kill();")
        ordered(method(self.PinnedProcesses, "Terminate"), "RequestExit(id)", "_pins[id.Pid].Process.WaitForExit(2000)")

    def test_automatic_scope_cannot_borrow_the_queue_or_kill_by_name(self):
        for code in (self.TaskProcessScope, self.TaskCleanupService, self.PinnedProcesses, self.ScopedSubtask,
                     method(self.runner, "HandleTimeout"), method(self.timeout, "HandleTimeout"),
                     method(self.runner, "CloseGamesAfterScriptExit"), method(self.exit_cleanup, "CloseGamesAfterScriptExit")):
            for bad in ("_tasks", "_scriptDescendants", "_learnedImageNames", "CleanupForStop", "RequestStop(",
                        "CaptureStopTargets(", "TerminateProcessName(", "TerminateProcessTree(", "TerminatePidTree",
                        "TryKill(", "CloseMainWindowsByPid(", "entireProcessTree", "_process.Terminate("):
                self.assertNotIn(bad, code)
        ordered(method(self.TaskProcessScope, "AccountedFor"), "before.Contains(pid) || tracker.Owns(pid)",
                "if (IsSharedHostProcess(item.Name)) return false;", "if (identity is null) return null;",
                "IsSameTaskSessionCandidate(identity.Value, tracker.SessionId)", "games.Contains(",
                "MatchesTaskSession(item) is not false", "ExactCleanupImageNames(",
                "BuildCleanupPlan(task, task.ScriptPath)", "MatchesCleanupImageName(item.Name, names)",
                "MatchesTaskSession(item) is not false",
                "AreTaskEvidenceTargetsAccounted(_windowTargets,", "_access.IsAlive",
                "FindCleanupWindowPids(", "if (!complete) return false;", "MatchesTaskSession(item) is not false")
        self.assertNotIn("bare.Contains", method(self.TaskProcessScope, "AccountedFor"))

    def test_cleanup_plan_is_script_scoped_and_matches_whole_image_names(self):
        plan = block(self.runner, self.runner.index("BuildCleanupPlan(", self.runner.index("internal static List<(string Stage")))
        ordered(plan, "if (!task.IsScriptTask) return plan;",
                "Path.GetExtension(scriptPath).Equals(", "StringComparison.OrdinalIgnoreCase",
                "AddUnique(launcherNames, Path.GetFileName(scriptPath))",
                "KeywordHelper.Normalize(task.LauncherProcess)", "KeywordHelper.Normalize(task.GameProcess)",
                "EndsWith(", "AddUnique(gameNames, item)")
        self.assertNotIn("task.Name", plan)
        self.assertNotIn("LooksLikeImageName", plan)
        self.assertNotIn("AddUnique(launcherNames, task.Name.Trim())", plan)
        exact = method(self.runner, "ExactCleanupImageNames")
        ordered(exact, "var name = NormalizeCleanupImageName(raw);",
                "if (name.Length != 0) result.Add(name);", "return result;")
        matches = method(self.runner, "MatchesCleanupImageName")
        ordered(matches, "var bare = ProcessHelper.BareImageName(imageName);",
                "return bare.Length != 0 && exactNames.Contains(bare);")
        self.assertNotIn("Contains(", plan)
        self.assertNotIn("bare.Contains", matches)

    def test_launch_exception_closes_log_tail_before_reporting_failure(self):
        core = method(self.runner, "RunOneTaskCore")
        ordered(core, "StartExternalLogTail(", "process = StartScript(", "catch (Exception ex)",
                "StopExternalLogTail(task)", "step.Cleanup.Record(new CleanupResult(false,", "return RunOutcome.CleanupUnconfirmed;",
                "MarkTaskError(message, name)", "RaiseTaskCompleted(", "abnormal: true)", "return RunOutcome.",
                "TrackProcess(process)", "scope.Begin(process.Pid, launchedAt)", "started();")

    def test_stop_during_launch_confirmation_leaves_process_registered(self):
        core = method(self.runner, "RunOneTaskCore")
        failed = branch(core, "(!confirmed)")
        stopped = branch(failed, "(_stopRequested)")
        self.assertNotIn("UntrackProcess(", stopped)
        ordered(stopped, "return RunOutcome.StopRequested;")
        ordered(failed, "return RunOutcome.StopRequested;", "UntrackProcess(process)")
        ordered(method(self.runner, "TerminateTrackedProcesses"), "lock (_sync)", "if (!_stopRequested || _stopCleanupStarted || _currentProcesses.Count == 0) return;",
                "CaptureStopTargets(", "directOnly: true)", "if (!targets.Complete) return;", "_scriptDescendants.Add(id)",
                "_currentProcesses.Contains(process) && process.Poll() is null && pins.IsAlive(id) is true", "pins.RequestExit(id)")
        ordered(failed, "step.Cleanup.Check(", "scope.Stop(", "if (step.Cleanup.Failure is not null) return FinishUnconfirmed();",
                "UntrackProcess(process)")

    def test_launch_monitor_failure_must_not_bypass_task_cleanup(self):
        core = method(self.runner, "RunOneTaskCore")
        ordered(core, "RunOutcome FinishLaunchFailure(", "if (!evidenceComplete)", "step.Cleanup.Record(new CleanupResult(false,",
                "else if (!_stopRequested)", "step.Cleanup.Check(", "scope.Stop(", "windowDiagnostics.Id, task)",
                "return step.Cleanup.Failure is null ? FinishWithLog(failure, abnormal: true) : FinishUnconfirmed();",
                "if (!complete)", "return FinishLaunchFailure(failure, complete);", "if (monitorOkWindow)",
                "return FinishLaunchFailure(failure, complete);")

    def test_subtask_stop_and_join_precede_resource_release(self):
        host = method(self.runner, "RunOneTask")
        ordered(host, "new TaskProcessScope(beforePids, baselineComplete, cleanupId)",
                "using var subtasks = new ScriptSubtaskService.SubtaskRun(_stopCancellation.Token)",
                "Interlocked.Increment(ref s_liveTaskWorkers)", "Interlocked.Increment(ref _liveTaskWorkers)",
                "RunOneTaskCore(task, index, total, step, () => { if (!task.HasEnabledSubtasks) return;",
                "subtasks.StartWorker((clock, cancellation) => RunSubtasksAsync(task, clock, cancellation, step.Cleanup));",
                "}, scope, out scriptExited)", "catch (Exception error) when (scope.Started)",
                "finally { try { subtasks.JoinWorker(task, outcome, step.Cleanup, () => _stopRequested, _correlation, Log); }",
                "finally", "LearnScriptDescendants(scope)", "RecordCandidateProcesses(",
                "Interlocked.Decrement(ref s_liveTaskWorkers)", "Interlocked.Decrement(ref _liveTaskWorkers)",
                "QueueAllTrackedProcessesForDisposeIfFinished()",
                "if (scriptExited && closeGames && !_stopRequested)", "step.Cleanup.Check(", "CloseGamesAfterScriptExit(",
                "return step.Cleanup.Resolve(outcome, _stopRequested);")
        for token in ("SubtaskRun(", "subtasks.StartWorker(", "subtasks.JoinWorker("):
            self.assertEqual(host.count(token), 1)
        for token in ("CreateLinkedTokenSource(", "Task.Run(", "GetAwaiter(", "subtaskStop"):
            self.assertNotIn(token, host)

        workers = block(self.subtask, self.subtask.index("class SubtaskRun"))
        self.assertIn("privatereadonlyCancellationTokenSource_stop=CancellationTokenSource.CreateLinkedTokenSource(parentStop);", workers)
        self.assertIn("privateTask?_worker;", workers)
        self.assertIn("publicvoidDispose()=>_stop.Dispose();", workers)
        self.assertEqual(method(self.subtask, "StartWorker"),
                         "varclock=Stopwatch.StartNew();_worker=Task.Run(()=>run(clock,_stop.Token));")
        # No cancellation callback or join exception can bypass the one shared cleanup record or the join.
        # Exact masked statements prohibit dead branches and early returns as well as dropped guards.
        self.assertEqual(method(self.subtask, "JoinWorker"),
                         "varworker=_worker;if(workerisnotnull){"
                         "if(outcome!=RunOutcome.Continue||cleanup.Failureisnotnull){"
                         "try{_stop.Cancel();}catch(Exceptionerror){"
                         "cleanup.Record(newCleanupResult(false,,correlation));FailureLog.Write(,error,correlation);}}"
                         "try{worker.GetAwaiter().GetResult();}catch(Exceptionerror){"
                         "cleanup.Record(newCleanupResult(false,,correlation));FailureLog.Write(,error,correlation);}}"
                         "elseif(task.HasEnabledSubtasks&&!stopRequested()){Log(task.DisplayName);}")
        for token in ("ProcessLauncher", "TaskProcessScope", "ProcessHelper", "Terminate(", "CleanupForStop",
                      "TrackProcess", "_currentProcesses", "CaptureStopTargets", "RaiseTaskCompleted", "RaiseFinished"):
            self.assertNotIn(token, workers)
        self.assertEqual(method(self.runner, "RunSubtasksAsync"),
            "returnScriptSubtaskService.RunSubtasksAsync(task,clock,cancellation,cleanup,"
            "()=>_pauseRequested,_correlation,CapturePidSnapshot,Log);")
        ordered(method(self.subtask, "RunSubtasksAsync"), "foreach (var step", "if (cleanup.Failure is not null) return;",
                "cancellation.ThrowIfCancellationRequested()", "if (cleanup.Failure is not null) return;",
                "process = StartSubtask(step, replayId, correlation, cleanup, CapturePidSnapshot, out replayErrors)",
                "catch (OperationCanceledException", "return;", "catch (Exception ex)", "finally",
                "if (!exited) cleanup.Record(StopSubtaskProcess(process, correlation))", "replayErrors.FinishAsync()",
                "DisposeSubtaskProcess(process, correlation)")

    def test_parent_subtask_scope_mutations_cannot_bypass_join_or_own_processes(self):
        test_name = "test_subtask_stop_and_join_precede_resource_release"
        cases = (
            ("runner", "subtasks.JoinWorker(task, outcome, step.Cleanup, () => _stopRequested, _correlation, Log);",
             "if (false) subtasks.JoinWorker(task, outcome, step.Cleanup, () => _stopRequested, _correlation, Log);"),
            ("runner", "using var subtasks = new ScriptSubtaskService.SubtaskRun(_stopCancellation.Token);",
             "var subtasks = new ScriptSubtaskService.SubtaskRun(_stopCancellation.Token);"),
            ("subtask", "CancellationTokenSource.CreateLinkedTokenSource(parentStop)", "new CancellationTokenSource()"),
            ("subtask", "public void Dispose() => _stop.Dispose();", "public void Dispose() { }"),
            ("subtask", "if (outcome != RunOutcome.Continue || cleanup.Failure is not null)",
             "if (outcome != RunOutcome.Continue && cleanup.Failure is not null)"),
            ("subtask", "try { _stop.Cancel(); }", "try { if (false) _stop.Cancel(); }"),
            ("subtask", "try { worker.GetAwaiter().GetResult(); }", "try { if (false) worker.GetAwaiter().GetResult(); }"),
            ("subtask", "_worker = Task.Run(() => run(clock, _stop.Token));",
             "ProcessLauncher.Start(null, null, null); _worker = Task.Run(() => run(clock, _stop.Token));"),
        )
        for owner, before, after in cases:
            with self.subTest(mutation=before):
                self.assert_mutation_is_detected(owner, before, after, test_name)

    def test_subtask_exit_requires_poll_evidence_even_after_gui_setup_failure(self):
        self.assertEqual(method(self.runner, "StopSubtaskProcess"),
                         "returnScriptSubtaskService.StopSubtaskProcess(process,correlation);")
        stop = method(self.subtask, "StopSubtaskProcess")
        ordered(stop, "process.Terminate(correlation)", "catch (Exception error)", "var code = process.Poll()",
                "if (code is not null)", "return new CleanupResult(true,", "catch (Exception error)",
                "return new CleanupResult(false,")
        self.assertEqual(stop.count("newCleanupResult(true,"), 1)
        ordered(method(self.subtask, "StartSubtask"), "var before = CapturePidSnapshot(", "ProcessLauncher.Start(",
                "return new ScopedSubtask(process, before, complete, launchedAt, correlation)", "var baseline = CapturePidSnapshot(",
                "Process.Start(info)", "new ScopedSubtask(new ManagedProcessAdapter(child), baseline, captured, startedAt, correlation)",
                "void StopSubtaskProcess(",
                "cleanup.Record(ScriptSubtaskService.StopSubtaskProcess(started, id))", "new GuiReplayErrorCapture(",
                "catch", "StopSubtaskProcess(owner, correlation)", "DisposeSubtaskProcess(owner, correlation)", "throw;")

        code = "".join(self.subtask.split())
        for forbidden in (_RAW_CLEANUP_TOKENS | {"_tasks", "_currentProcesses", "_scriptDescendants",
                            "CleanupForStop", "CaptureStopTargets", "_process.Terminate",
                            "TaskProcessTracker", "TaskCleanupService", "ScriptTaskProcess"}):
            self.assertNotIn(forbidden, code)
        self.assertEqual(code.count("ProcessLauncher.Start("), 1)
        self.assertEqual(code.count("Process.Start("), 1)
        self.assertEqual(code.count("process.Terminate(correlation)"), 1)
        self.assertEqual(code.count("_scope.Stop("), 1)
        self.assertEqual(code.count("_scope.Begin("), 1)
        self.assertEqual(code.count("CapturePidSnapshot("), 2)
        ordered(method(self.ScopedSubtask, "Poll"), "_scope.Observe()", "_process.Poll()", "return _confirmed ? exit : null;")
        ordered("".join(self.ScopedSubtask.split()), "_scope.Begin(process.Pid, launchedAt)", "_confirmed = false;",
                "_confirmed = _scope.Stop(", ").Confirmed;")

    def test_first_cleanup_failure_survives_success_stop_and_exception(self):
        ordered(method(self.runner, "Record"), "if (!result.Confirmed)",
                "Interlocked.CompareExchange(ref _failure, result, null)")
        ordered(method(self.runner, "Check"), "Record(verify())", "catch (Exception error)",
                "Record(new CleanupResult(false, stage, correlation))", "FailureLog.Write(")
        ordered(method(self.runner, "Resolve"), "if (Failure is not null) return RunOutcome.CleanupUnconfirmed;",
                "return stopRequested ? RunOutcome.StopRequested : outcome;")
        ordered(method(self.runner, "RunCore"), "var step = new TaskStep()", "outcome = RunOneTask(",
                "catch (Exception ex)", "outcome = step.Cleanup.Resolve(RunOutcome.Continue, _stopRequested)",
                "if (outcome != RunOutcome.CleanupUnconfirmed)", "finally", "s_taskThreadSlots.Release()")

    def test_script_exit_uncertainty_is_not_a_successful_no_match(self):
        self.assertEqual(method(self.runner, "CloseGamesAfterScriptExit"),
                         "returnScriptTaskExitCleanup.CloseGamesAfterScriptExit(task,correlation,"
                         "(stage,games)=>scope.Stop(stage,correlation,task,games),Log);")
        close = method(self.exit_cleanup, "CloseGamesAfterScriptExit")
        self.assertEqual(close.count("stopOwnedGames("), 1)
        self.assertEqual(close.count("ProcessHelper."), 1)
        ordered(close, "KeywordHelper.Normalize(task.GameProcess)", "ProcessHelper.BareImageName(Path.GetFileName(item))",
                "if (name.Length == 0) return new CleanupResult(false, cleanupStage, correlation)", "games.Add(name)",
                "catch (ArgumentException)", "return new CleanupResult(false, cleanupStage, correlation)",
                "var result = stopOwnedGames(cleanupStage, games)", "return result;")
        self.assertNotIn("newCleanupResult(true,", close)
        stop = method(self.TaskProcessScope, "Stop")
        ordered(stop, "Observe(force: true)", "if (tracker is null || _scriptPid == 0) return new CleanupResult(false, stage, id)",
                "if (IsSharedHostProcess(item.ImageName)) return false;", "if (games is null) return true;",
                "if (item.Pid == _scriptPid) return false;", "if (games.Count != 0) return games.Contains(bare);",
                "tracker.Depth(item) <= 2", "!CandidateProcessBlocklist.Contains(item.ImageName)",
                "var targets = tracker.Snapshot(Matches, includeRoot: games is null, complete: _complete && _access.Complete && AccountedFor(",
                "games is not null && TaskCleanupService.IsCompleteEmpty(targets)",
                "new CleanupResult(true, stage, id)",
                "TaskCleanupService.Stop(targets, _access.IsAlive, _access.Terminate, stage, id)", "Observe(force: true)",
                "var after = tracker.Snapshot(", "if (!result.Confirmed || !after.Complete || !targets.Identities.SequenceEqual(after.Identities))",
                "return new CleanupResult(false, stage, id)", "return result;")
        self.assertEqual(stop.count("TaskCleanupService.Stop("), 1)
        self.assertIn("gamesisnotnull&&TaskCleanupService.IsCompleteEmpty(targets)", stop)
        self.assertNotIn("_windowTargets", stop)

    def test_timeout_skip_and_task_scoped_cleanup_have_distinct_outcomes(self):
        owner = method(self.runner, "HandleTimeout")
        ordered(owner, "return ScriptTaskTimeout.HandleTimeout(task, name, cleanup, _correlation,",
                "() => UntrackProcess(process)", "() => scope.Stop(", "_correlation, task), Log, RaiseStatus);")
        self.assertEqual(owner.count("scope.Stop("), 1)
        timeout = method(self.timeout, "HandleTimeout")
        skip = branch(timeout, "(task.TimeoutAction == TimeoutActions.SkipAndContinue)")
        ordered(skip, "untrackCurrent()", "return RunOutcome.Continue;")
        for forbidden in ("CleanupProcessesForTasks(", "cleanup.Check(", "TerminateTrackedProcess(", "scope.Stop(", "stopCurrentTask"):
            self.assertNotIn(forbidden, skip)
        self.assertNotIn("_tasks", timeout)
        self.assertEqual(timeout.count("stopCurrentTask"), 1)
        ordered(timeout, "var stopAll = task.TimeoutAction == TimeoutActions.StopAll", "cleanup.Check(",
                "correlation, stopCurrentTask)", "finally { untrackCurrent(); }",
                "if (cleanup.Failure is not null) return RunOutcome.CleanupUnconfirmed;",
                "if (stopAll) return RunOutcome.StopAll;", "return RunOutcome.Continue;")
        ordered(method(self.runner, "RunOneTaskCore"), "var timeoutOutcome = HandleTimeout(task, process, name, step.Cleanup, scope)",
                "if (task.TimeoutAction != TimeoutActions.SkipAndContinue)", "StopExternalLogTail(task)",
                "step.Completion = new(elapsed,", "return timeoutOutcome;")

    def test_new_task_step_and_timeout_modules_do_not_add_process_authority(self):
        for text in (self.steps, self.timeout, re.sub(r"ProcessHelper\s*\.\s*BareImageName\s*\(", "BareImageName(", self.exit_cleanup)):
            self.assertNotRegex(text, r"\b(?:ProcessHelper|ProcessLauncher|NativeMethods|CleanupForStop|"
                                      r"CaptureStopTargets|TaskProcessScope|TaskCleanupService|_tasks|"
                                      r"_scriptDescendants|_currentProcesses|Kill|Terminate)\b")
        for file in (STEP, TIMEOUT, SUBTASK, EXIT_CLEANUP):
            for project in (RUNNER_CHECKS, APP / "Yomori.App.csproj"):
                inventory = _project_compile_inventory(project, file)
                self.assertEqual(inventory["guaranteed"], 1, (project, file, inventory))
                self.assertEqual(inventory["possible"], 1, (project, file, inventory))
            link = _project_compile_inventory(RUNNER_CHECKS, file)["entries"][0]
            self.assertTrue(link["link"])
            self.assertFalse(link["glob"])

    def test_manual_stop_verifier_can_only_consume_host_evidence(self):
        for forbidden in (_RAW_CLEANUP_TOKENS | {"ProcessHelper", "NativeMethods", "ProcessLauncher",
                          "Terminate", "Wait", "Poll", "Dispose", "RequestExit", "TrackProcess", "UntrackProcess",
                          "CaptureStopTargets", "TaskCleanupService", "TaskProcessScope", "CleanupTargets",
                          "_tasks", "_currentProcesses", "_scriptDescendants", "CleanupForStop"}):
            self.assertNotRegex(self.manual_stop, rf"\b{re.escape(forbidden)}\b")
        self.assertEqual(self.runner.count("ScriptManualStopVerification.VerifyDirectExit("), 1)
        self.assertEqual(self.runner.count("ScriptManualStopVerification.ReportCleanupResult("), 1)
        self.assertEqual(method(self.manual_stop, "VerifyDirectExit").count("poll(process)"), 1)
        self.assertEqual(method(self.manual_stop, "ReportCleanupResult").count("describeLeftovers()"), 1)
        for project in (RUNNER_CHECKS, APP / "Yomori.App.csproj"):
            inventory = _project_compile_inventory(project, MANUAL_STOP)
            self.assertEqual(inventory["guaranteed"], 1, (project, inventory))
            self.assertEqual(inventory["possible"], 1, (project, inventory))

    def test_collect_descendants_before_stopping_roots_and_recheck_afterwards(self):
        collect = method(self.runner, "CaptureStopTargets")
        ordered(collect, "ProcessHelper.SnapshotProcesses(out var complete,", "complete &= snapshot.Count != 0;",
                "complete &= NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var executionSession);",
                "if (!directOnly)", "names.UnionWith(ExactCleanupImageNames(_learnedImageNames))",
                "descendants.UnionWith(_scriptDescendants)",
                "directPids.Add(process.Pid)", "foreach (var task in tasks)", "if (!task.IsScriptTask) continue;",
                "names.UnionWith(ExactCleanupImageNames(", "BuildCleanupPlan(task, scriptPath)", "FindCleanupWindowPids(",
                "complete &= windowsComplete;", "requestedHit = requested.Remove(item.Pid)", "direct = directPids.Contains(item.Pid)",
                "requestedHit || direct || MatchesCleanupImageName(item.Name, names)",
                "if (!configured && !known.Contains(item.Pid)) continue;", "if (IsSharedHostProcess(item.Name)) continue;",
                "pins.Track(item, observedAt)", "IsManualStopTarget(identity.Value, executionSession, direct)",
                "if (configured || descendants.Contains(identity.Value))", "complete &= requested.Count == 0;",
                "snapshot.ToLookup(item => item.ParentPid)", "while (parents.TryDequeue(out var parent))",
                "IsSharedHostProcess(item.Name)", "IsSharedHostProcess(id.Value.ImageName)",
                "id.Value.Created < parent.Created || !IsSameTaskSessionCandidate(id.Value, parent.SessionId)",
                "parents.Enqueue(id.Value)",
                "new CleanupTargets(", "complete && pins.Complete)")
        for bad in (".Kill(", ".Terminate(", "RequestExit("):
            self.assertNotIn(bad, collect)
        self.assertNotIn("bare.Contains", collect)
        ordered(method(self.runner, "CleanupProcessesForTasks"), "if (!_stopRequested) return new CleanupResult(false,",
                "var targets = CaptureStopTargets(tasks, directProcesses, pins)", "pins.Terminate(id)",
                "if (pins.IsAlive(id) is true) ProcessHelper.CloseMainWindowsByPid(id.Pid,",
                "TaskCleanupService.Stop(targets, pins.IsAlive, StopManually, scopeLabel, _correlation)",
                "var complete = result.Confirmed || TaskCleanupService.IsCompleteEmpty(targets)",
                "complete &= _earlyStopComplete;", "complete = ScriptManualStopVerification.VerifyDirectExit(directProcesses, complete, PollTrackedProcess,",
                "pid => FailureLog.Write(", "var remaining = CaptureStopTargets(tasks, directProcesses, finalPins)",
                "return ReportCleanupResult(scopeLabel, complete, remaining)")
        ordered(method(self.manual_stop, "VerifyDirectExit"), "foreach (var process in directProcesses)",
                "if (poll(process) is not null) continue;", "complete = false;",
                "recordUnconfirmed(process.Pid)", "return complete;")

    def test_empty_sets_need_complete_evidence_and_manual_wait_has_no_false_failure(self):
        ordered(method(self.TaskCleanupService, "Stop"),
                "if (!targets.Complete || targets.Identities.Count == 0) return new CleanupResult(false, stage, correlation)")
        self.assertIn("internalstaticboolIsCompleteEmpty(CleanupTargetstargets)=>targets.Complete&&targets.Identities.Count==0;",
                      "".join(self.process.split()))
        ordered(method(self.runner, "CleanupForStop"), "if (!_stopRequested) return new CleanupResult(false,",
                "if (processes.Count == 0 && tasks.Count == 0)", "return new CleanupResult(false,", "return CleanupProcessesForTasks(")
        cleanup = method(self.runner, "CleanupProcessesForTasks")
        self.assertEqual(cleanup.count("TaskCleanupService.IsCompleteEmpty("), 1)
        self.assertIn("varremaining=CaptureStopTargets(", cleanup)
        ordered(method(self.runner, "ReportCleanupResult"),
                "return ScriptManualStopVerification.ReportCleanupResult(scopeLabel, complete, remaining.Complete,",
                "remaining.Identities.Count", "remaining.Identities.Select(", "_correlation, Log);")
        ordered(method(self.manual_stop, "ReportCleanupResult"),
                "if (!complete || !remainingComplete || remainingCount != 0)",
                "return new CleanupResult(false, scopeLabel, correlation);",
                "return new CleanupResult(true, scopeLabel, correlation);")
        stop = method(self.TaskProcessScope, "Stop")
        ordered(stop,
                "games is not null && TaskCleanupService.IsCompleteEmpty(targets)",
                "new CleanupResult(true, stage, id)", "TaskCleanupService.Stop(",
                "Observe(force: true)", "var after = tracker.Snapshot(",
                "!after.Complete || !targets.Identities.SequenceEqual(after.Identities)")

    def assert_cleanup_wrappers(self, runner, process):
        runner_types = _type_records(runner)
        for name in _CLEANUP_TYPES:
            matches = [record for record in runner_types if record["name"] == name]
            self.assertEqual(len(matches), 1, f"ScriptRunner declarations of {name}")
            record = matches[0]
            self.assertEqual(
                _canonical_header(record["header"]),
                _canonical_header(_WRAPPER_HEADERS[name]),
                f"ScriptRunner wrapper header for {name}",
            )
            actual = _member_counts(record)
            expected = _canonical_counts(_WRAPPER_MEMBERS[name])
            if actual != expected:
                raise AssertionError(
                    f"ScriptRunner wrapper {name} members differ: "
                    f"extra={actual - expected}, missing={expected - actual}"
                )

        kernel_types = _type_records(process)
        for name in _CLEANUP_TYPES:
            matches = [record for record in kernel_types if record["name"] == name]
            self.assertEqual(len(matches), 1, f"kernel declarations of {name}")
            self.assertEqual(
                _canonical_header(matches[0]["header"]),
                _canonical_header(_KERNEL_HEADERS[name]),
                f"kernel header for {name}",
            )

        wrapper_names = set(_CLEANUP_TYPES)
        for record in runner_types:
            owner = record["name"]
            if owner in wrapper_names:
                continue
            for member in _parsed_members(record):
                if member.kind != "method" or not member.body:
                    continue
                tokens = set(member.header + member.params + member.body)
                core = tokens & wrapper_names
                if core and (owner, member.name) not in _ALLOWED_CLEANUP_USERS:
                    raise AssertionError(
                        f"Unexpected cleanup implementation references in {owner}.{member.name}: "
                        f"{sorted(core)}"
                    )
                if "ScriptTaskProcess" in tokens:
                    raise AssertionError(
                        f"ScriptRunner kernel reference outside compatibility wrappers: "
                        f"{owner}.{member.name}"
                    )
                raw = tokens & _RAW_CLEANUP_TOKENS
                if raw:
                    raise AssertionError(
                        f"Raw process cleanup primitive in {owner}.{member.name}: {sorted(raw)}"
                    )

    def assert_kernel_implementation(self, process):
        records = _type_records(process)
        allowed_types = {"ScriptTaskProcess", *_CLEANUP_TYPES}
        unexpected_types = sorted({
            record["name"] for record in records if record["name"] not in allowed_types
        })
        if unexpected_types:
            raise AssertionError(
                f"Unexpected cleanup type declarations in ScriptTaskProcess.cs: "
                f"{unexpected_types}"
            )
        host = _single_type(process, "ScriptTaskProcess", "kernel host")
        for member in _parsed_members(host):
            if member.kind != "type":
                raise AssertionError(
                    f"Unexpected outer ScriptTaskProcess member: {member.kind} {member.name}"
                )
        kernel_types = {
            name: _single_type(process, name, "kernel")
            for name in _CLEANUP_TYPES
        }
        for name, signatures in _KERNEL_METHODS.items():
            expected = Counter(
                _canonical_header(signature)
                for signature in signatures + _KERNEL_HELPERS.get(name, ())
            )
            actual = Counter(
                member.header for member in _parsed_members(kernel_types[name])
                if member.kind == "method" and (member.header in expected or not _pure_scalar_helper(member))
            )
            if actual != expected:
                raise AssertionError(
                    f"Kernel method set for {name} differs: "
                    f"extra={actual - expected}, missing={expected - actual}"
                )
        for name in ("ProcessIdentity", "CleanupTargets"):
            methods = [
                member for member in _parsed_members(kernel_types[name])
                if member.kind == "method"
            ]
            if methods:
                raise AssertionError(
                    f"Kernel {name} must not declare methods: "
                    f"{[member.header for member in methods]}"
                )
        for name, record in kernel_types.items():
            for member in _parsed_members(record):
                if member.kind != "method":
                    continue
                # Compare operation multiplicities as well as receivers and inputs;
                # a method-level whitelist of token names alone misses extra calls.
                contract = _PROCESS_EFFECT_CONTRACTS.get((name, member.name), ())
                expected_calls = Counter(t for call in contract for t in _tokens(call)
                                         if t in _PROCESS_EFFECTS)
                actual_calls = Counter(t for t in member.body if t in _PROCESS_EFFECTS)
                self.assertEqual(actual_calls, expected_calls, f"{name}.{member.name} operations")
                for call in contract:
                    self.assertIn(" ".join(_tokens(call)), " ".join(member.body),
                                  f"{name}.{member.name} must use the pinned operation")
                used = set(member.header + member.params + member.body) & _KERNEL_PROCESS_TOKENS
                allowed = _KERNEL_METHOD_PROCESS_TOKENS.get((name, member.name), set())
                if used - allowed:
                    raise AssertionError(
                        f"Unexpected process operation in kernel {name}.{member.name}: "
                        f"{sorted(used - allowed)}"
                    )

        for name, record in kernel_types.items():
            tokens = set(_tokens(record["header"] + record["body"]))
            self.assertNotIn("_inner", tokens, f"kernel {name} must not be a forwarding wrapper")
            self.assertNotIn("ScriptTaskProcess", tokens, f"kernel {name} must implement directly")

        service = kernel_types["TaskCleanupService"]
        stop = _method_members(service, "Stop")
        self.assertEqual(len(stop), 1)
        self.assertEqual(stop[0].body_kind, "block")
        stop_body = _method_body_text(stop[0])
        self.assertTrue(stop_body.startswith(
            "if ( ! targets . Complete || targets . Identities . Count == 0 ) "
            "return new CleanupResult ( false , stage , correlation ) ; var complete = true ;"))
        self.assertIn("foreach ( var id in targets . Identities ) { try { var alive = isAlive ( id ) ; "
                      "if ( ! alive . HasValue ) complete = false ; if ( alive is true ) terminate ( id ) ; }",
                      stop_body)
        ordered("".join(stop_body.split()),
                "foreach ( var id in targets . Identities )",
                "if ( alive is true ) terminate ( id )",
                "VerifyEmpty ( targets , isAlive , correlation )",
                "new CleanupResult ( complete && empty , stage , correlation )")
        verify = _method_members(service, "VerifyEmpty")
        self.assertEqual(len(verify), 1)
        self.assertEqual(verify[0].body_kind, "block")
        verify_body = _method_body_text(verify[0])
        ordered("".join(verify_body.split()),
                "foreach ( var id in targets . Identities )",
                "if ( isAlive ( id ) is false ) continue ;",
                "empty = false ;",
                "return empty ;")
        empty = _method_members(service, "IsCompleteEmpty")
        self.assertEqual(len(empty), 1)
        self.assertIn("targets . Complete && targets . Identities . Count == 0", _method_body_text(empty[0]))

        tracker = kernel_types["TaskProcessTracker"]
        for name in ("Register", "Observe"):
            member = _method_members(tracker, name)
            self.assertEqual(len(member), 1)
            self.assertEqual(member[0].body_kind, "block")
            compact = "".join(member[0].body)
            self.assertIn("_owned.Add", compact, name)
        snapshot = _method_members(tracker, "Snapshot")
        self.assertEqual(len(snapshot), 1)
        self.assertIn("_owned.Values.Where", "".join(snapshot[0].body))

        targets = kernel_types["CleanupTargets"]
        target_body = "".join(_tokens(targets["body"]))
        self.assertIn("Array.AsReadOnly(identities.Distinct().ToArray())", target_body)

        pins = kernel_types["PinnedProcesses"]
        exit_member, = _method_members(pins, "RequestExit")
        # The pin/identity/self/exited checks must guard the one actual termination.
        self.assertEqual(exit_member.body, _tokens(
            "var pin = _pins[id.Pid]; "
            "if (pin.Id != id || id.Pid == Environment.ProcessId) throw new InvalidOperationException(); "
            "if (pin.Process.HasExited) return; pin.Process.Kill();"
        ))
        for name, required in {
            "Track": ("Process.GetProcessById", "DangerousGetHandle", "_pins.Add"),
            "IsAlive": ("_pins.TryGetValue", "HasExited"),
            "RequestExit": ("RequestExit", "Process.Kill"),
            "Terminate": ("RequestExit(id)", "WaitForExit(2000)"),
        }.items():
            member = _method_members(pins, name)
            self.assertEqual(len(member), 1, name)
            self.assertEqual(member[0].body_kind, "block", name)
            compact = "".join(member[0].body)
            for token in required:
                if token == "RequestExit" and name == "RequestExit":
                    self.assertIn("Process.Kill", compact, name)
                    continue
                self.assertIn(token, compact, name)

    def assert_cleanup_single_source(self, runner):
        if self.other_cleanup_declarations:
            raise AssertionError(
                f"Second cleanup implementation source: {self.other_cleanup_declarations}"
            )

    def assert_kernel_link_once(self):
        inventories = {}
        for project in sorted(WINUI.rglob("*.csproj")):
            resolved = project.resolve()
            if any(part in {"bin", "obj"} for part in resolved.parts):
                continue
            inventories[resolved] = _project_compile_inventory(project, PROCESS)

        app_project = (WINUI / "src/Yomori.App/Yomori.App.csproj").resolve()
        self.assertIn(app_project, inventories, "Yomori.App.csproj must exist")
        app = inventories[app_project]
        self.assertEqual(
            app["guaranteed"], 1,
            f"Yomori.App must unconditionally compile ScriptTaskProcess.cs once: {app}",
        )
        self.assertEqual(
            app["possible"], 1,
            f"Yomori.App has ambiguous ScriptTaskProcess.cs compile items: {app}",
        )

        runner = inventories.get(RUNNER_CHECKS.resolve())
        self.assertIsNotNone(runner, "RunnerMemoryChecks.csproj must exist")
        self.assertEqual(
            runner["enable_default"], "false",
            "RunnerMemoryChecks must disable default compile items",
        )
        self.assertEqual(
            runner["guaranteed"], 1,
            f"RunnerMemoryChecks must unconditionally link ScriptTaskProcess.cs once: {runner}",
        )
        self.assertEqual(
            runner["possible"], 1,
            f"RunnerMemoryChecks has ambiguous ScriptTaskProcess.cs links: {runner}",
        )
        linked = runner["entries"][0]
        self.assertFalse(
            linked["glob"],
            f"RunnerMemoryChecks link must name ScriptTaskProcess.cs explicitly: {linked}",
        )
        self.assertTrue(
            linked["link"],
            "ScriptTaskProcess.cs link needs an explicit Link metadata value",
        )

        for project, inventory in inventories.items():
            if project in (app_project, RUNNER_CHECKS.resolve()):
                continue
            self.assertEqual(
                inventory["possible"], 0,
                f"Unexpected ScriptTaskProcess.cs compile item in {project}: {inventory}",
            )

    def test_process_kernel_is_extracted_and_script_runner_forwards(self):
        runner = mask_csharp(self.runner, keep_interpolations=True)
        process = mask_csharp(self.process, keep_interpolations=True)
        self.assert_cleanup_wrappers(runner, process)
        self.assert_kernel_implementation(process)
        self.assert_cleanup_single_source(runner)
        self.assert_kernel_link_once()

    def test_safe_new_method_name_and_duplicate_kernel_operations(self):
        harmless = self.runner.replace("    private sealed class PinnedProcesses(",
            "    private static bool StopBannerPulse() => true;\n    private sealed class PinnedProcesses(", 1)
        self.assertNotEqual(harmless, self.runner)
        with patch.object(LocalScriptLifecycle, "runner", harmless):
            self.test_process_kernel_is_extracted_and_script_runner_forwards()
        inserted = self.process.replace("        public bool? IsAlive(ProcessIdentity id)",
            "        private static bool IsPositive(long count) => count > 0;\n        public bool? IsAlive(ProcessIdentity id)", 1)
        self.assertNotEqual(inserted, self.process)
        with patch.object(LocalScriptLifecycle, "process", inserted):
            self.test_process_kernel_is_extracted_and_script_runner_forwards()
        for old, added in (
            ("if (pin.Process.HasExited) return;", "pin.Process.Kill();"),
            ("var alive = isAlive(id);", "terminate(id);"),
            ("var alive = isAlive(id);", 'var info = $"extra {Process.GetProcessById(id.Pid)}";'),
        ):
            with self.subTest(added=added):
                self.assert_mutation_is_detected("process", old, added + " " + old,
                    "test_process_kernel_is_extracted_and_script_runner_forwards")

    def test_static_msbuild_literal_truth_table(self):
        for text, expected in (
            ("'b' == 'B'", "true"), ("'a' != 'A'", "false"),
            ("('$(Cfg)' == 'Release' Or true) And !false", "true"),
            ("false And ('$(Cfg)' == 'Release')", "false"),
            ("'$(Cfg)' == 'Release'", "conditional"), ("'f a l s e'", "conditional"),
            ("Exists('other')", "conditional"), ("'a' == 'A' nonsense", "conditional"),
        ):
            with self.subTest(text=text):
                self.assertEqual(_condition_state(text), expected)

    def test_kernel_compile_links_handle_conditions_and_removes(self):
        module = sys.modules[__name__]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            app_dir = root / "src/Yomori.App"
            runner_dir = root / "tests/RunnerMemoryChecks"
            target = app_dir / "Services/Scripting/ScriptTaskProcess.cs"
            target.parent.mkdir(parents=True)
            target.write_text("// test", encoding="utf-8")
            runner_dir.mkdir(parents=True)
            app_project = app_dir / "Yomori.App.csproj"
            runner_project = runner_dir / "RunnerMemoryChecks.csproj"
            link = r"..\..\src\Yomori.App\Services\Scripting\ScriptTaskProcess.cs"
            link_metadata = 'Link="Production/Services/Scripting/ScriptTaskProcess.cs"'

            def write_projects(app_xml="", runner_xml=""):
                app_project.write_text(
                    f'<Project Sdk="Microsoft.NET.Sdk">{app_xml}</Project>',
                    encoding="utf-8",
                )
                runner_project.write_text(
                    f'<Project Sdk="Microsoft.NET.Sdk">{runner_xml}</Project>',
                    encoding="utf-8",
                )

            def runner_xml(
                *,
                include=link,
                compile_attrs="",
                item_group_attrs="",
                prefix="",
                suffix="",
                default_compile="false",
                default_attrs="",
                metadata=link_metadata,
            ):
                return (
                    f"<PropertyGroup><EnableDefaultCompileItems {default_attrs}>"
                    f"{default_compile}</EnableDefaultCompileItems></PropertyGroup>"
                    f"<ItemGroup {item_group_attrs}>{prefix}"
                    f'<Compile Include="{include}" {metadata} {compile_attrs} />'
                    f"{suffix}</ItemGroup>"
                )

            def assert_passes():
                with (
                    patch.object(module, "WINUI", root),
                    patch.object(module, "PROCESS", target),
                    patch.object(module, "RUNNER_CHECKS", runner_project),
                ):
                    self.assert_kernel_link_once()

            def assert_fails():
                with (
                    patch.object(module, "WINUI", root),
                    patch.object(module, "PROCESS", target),
                    patch.object(module, "RUNNER_CHECKS", runner_project),
                ):
                    with self.assertRaises(AssertionError):
                        self.assert_kernel_link_once()

            write_projects("", runner_xml())
            assert_passes()
            write_projects("", runner_xml(compile_attrs="""Condition="('A' == 'a') And !false" """))
            assert_passes()
            write_projects("", runner_xml(suffix=f"""<Compile Include="{link}" Condition="'a' != 'A'" />"""))
            assert_passes()
            write_projects("", runner_xml(compile_attrs="""Condition="'a' != 'A'" """))
            assert_fails()
            write_projects('<PropertyGroup><EnableDefaultItems>false</EnableDefaultItems></PropertyGroup>', runner_xml())
            assert_fails()

            write_projects(
                "",
                runner_xml(compile_attrs='Condition="\'$(Configuration)\' == \'Release\'"'),
            )
            assert_fails()
            write_projects(
                "",
                runner_xml(item_group_attrs='Condition="\'$(Configuration)\' == \'Debug\'"'),
            )
            assert_fails()
            write_projects("", runner_xml(compile_attrs='Condition="\'false\'"'))
            assert_fails()
            write_projects(
                "",
                runner_xml(suffix=f'<Compile Remove="{link}" />'),
            )
            assert_fails()
            write_projects(
                "",
                runner_xml(prefix=f'<Compile Remove="{link}" />'),
            )
            assert_passes()
            write_projects(
                "",
                runner_xml(include=r"..\..\src\Yomori.App\Services\Scripting\*.cs"),
            )
            assert_fails()
            write_projects(
                "",
                runner_xml(default_compile="true"),
            )
            assert_fails()
            write_projects(
                "",
                runner_xml(default_attrs='Condition="\'$(Configuration)\' == \'Release\'"'),
            )
            assert_fails()

            for alternate in (
                link.replace("\\", "/"),
                r"$(MSBuildProjectDirectory)\..\..\src\Yomori.App\Services\Scripting\ScriptTaskProcess.cs",
                r"$(MSBuildThisFileDirectory)..\..\src\Yomori.App\Services\Scripting\ScriptTaskProcess.cs",
            ):
                with self.subTest(link=alternate):
                    write_projects("", runner_xml(include=alternate))
                    assert_passes()

            write_projects("", runner_xml())
            write_projects(
                '<ItemGroup><Compile Remove="Services\\Scripting\\ScriptTaskProcess.cs" /></ItemGroup>',
                runner_xml(),
            )
            assert_fails()
            write_projects(
                '<ItemGroup><Compile Include="Services\\Scripting\\ScriptTaskProcess.cs" /></ItemGroup>',
                runner_xml(),
            )
            assert_fails()
            write_projects(
                "<PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>"
                '<ItemGroup><Compile Include="Services\\Scripting\\ScriptTaskProcess.cs" /></ItemGroup>',
                runner_xml(),
            )
            assert_passes()
            write_projects(
                "<PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>",
                runner_xml(),
            )
            assert_fails()

    def assert_mutation_is_detected(self, attribute, old, new, test_name):
        original = getattr(LocalScriptLifecycle, attribute)
        self.assertEqual(original.count(old), 1, old)
        changed = original.replace(old, new)
        self.assertNotEqual(original, changed)
        with patch.object(LocalScriptLifecycle, attribute, changed):
            with self.assertRaises(AssertionError):
                getattr(self, test_name)()

    def test_cleanup_forwarding_mutations_are_rejected(self):
        test_name = "test_process_kernel_is_extracted_and_script_runner_forwards"
        verify_forwarding = (
            "        internal static bool VerifyEmpty(CleanupTargets targets, "
            "Func<ProcessIdentity, bool?> isAlive, string correlation) =>\n"
            "            ScriptTaskProcess.TaskCleanupService.VerifyEmpty("
            "targets.Kernel, id => isAlive(id), correlation);"
        )
        terminate_forwarding = (
            "        public void Terminate(ProcessIdentity id) => _inner.Terminate(id);"
        )
        pinned_anchor = (
            "    private sealed class PinnedProcesses(string correlation) : IDisposable"
        )
        duplicate_stop = (
            "    private static CleanupResult DuplicateStop(CleanupTargets targets, "
            "Func<ProcessIdentity, bool?> isAlive,\n"
            "        Action<ProcessIdentity> terminate, string stage, string correlation)\n"
            "    {\n"
            "        if (!targets.Complete || targets.Identities.Count == 0)\n"
            "            return new CleanupResult(false, stage, correlation);\n"
            "        foreach (var id in targets.Identities)\n"
            "        {\n"
            "            if (isAlive(id) is true) terminate(id);\n"
            "        }\n"
            "        return new CleanupResult(false, stage, correlation);\n"
            "    }\n\n"
        )
        duplicate_type = (
            "    private sealed class DuplicateScope\n"
            "    {\n"
            "        private sealed class TaskCleanupService { }\n"
            "    }\n\n"
        )
        with self.subTest(mutation="terminate-delegate-replaced-with-noop"):
            self.assert_mutation_is_detected(
                "runner", "id => terminate(id)", "_ => { }", test_name
            )
        with self.subTest(mutation="stage-and-correlation-swapped"):
            self.assert_mutation_is_detected(
                "runner", "stage, correlation);", "correlation, stage);", test_name
            )
        with self.subTest(mutation="verify-empty-forwarding-deleted"):
            self.assert_mutation_is_detected(
                "runner", verify_forwarding, "", test_name
            )
        with self.subTest(mutation="duplicate-stop-implementation-inserted"):
            self.assert_mutation_is_detected(
                "runner", pinned_anchor, duplicate_stop + pinned_anchor, test_name
            )
        with self.subTest(mutation="pinned-terminate-forwarding-deleted"):
            self.assert_mutation_is_detected(
                "runner", terminate_forwarding, "", test_name
            )
        with self.subTest(mutation="forwarding-target-changed"):
            self.assert_mutation_is_detected(
                "runner",
                "public void Terminate(ProcessIdentity id) => _inner.Terminate(id);",
                "public void Terminate(ProcessIdentity id) => _inner.RequestExit(id);",
                test_name,
            )
        with self.subTest(mutation="default-parameter-added"):
            self.assert_mutation_is_detected(
                "runner",
                "public bool? IsAlive(ProcessIdentity id) => _inner.IsAlive(id);",
                "public bool? IsAlive(ProcessIdentity id = default) => _inner.IsAlive(id);",
                test_name,
            )
        with self.subTest(mutation="forwarding-return-value-replaced"):
            self.assert_mutation_is_detected(
                "runner",
                "new(_inner.Snapshot(id => matches(id), includeRoot, complete));",
                "null;",
                test_name,
            )
        with self.subTest(mutation="second-cleanup-type-declaration-inserted"):
            self.assert_mutation_is_detected(
                "runner", pinned_anchor, duplicate_type + pinned_anchor, test_name
            )
        kernel_anchor = (
            "    internal sealed class PinnedProcesses(string correlation) : IDisposable"
        )
        extra_kernel = (
            "    internal sealed class ExtraCleanupKernel\n"
            "    {\n"
            "        public static bool Stop(ProcessIdentity id) => id.Pid > 0;\n"
            "    }\n\n"
        )
        with self.subTest(mutation="extra-kernel-type-inserted"):
            self.assert_mutation_is_detected(
                "process", kernel_anchor, extra_kernel + kernel_anchor, test_name
            )
        with self.subTest(mutation="extra-outer-kernel-method-inserted"):
            self.assert_mutation_is_detected(
                "process",
                "    internal static class TaskCleanupService\n",
                "    private static void RunCleanup() { }\n\n"
                "    internal static class TaskCleanupService\n",
                test_name,
            )
        with self.subTest(mutation="extra-kernel-overload-inserted"):
            self.assert_mutation_is_detected(
                "process",
                "    internal static class TaskCleanupService\n    {\n",
                "    internal static class TaskCleanupService\n    {\n"
                "        internal static bool VerifyEmpty(CleanupTargets targets) "
                "=> targets.Complete;\n",
                test_name,
            )
        owns = "        public bool Owns(int pid) => _owned.ContainsKey(pid);"
        with self.subTest(mutation="duplicate-kernel-method-inserted"):
            self.assert_mutation_is_detected(
                "process", owns, owns + "\n" + owns, test_name
            )
        identity_declaration = (
            "    internal readonly record struct ProcessIdentity("
            "int Pid, long Created, uint SessionId, string ImageName);"
        )
        with self.subTest(mutation="fake-identity-declaration-moved-into-string"):
            self.assert_mutation_is_detected(
                "process",
                identity_declaration,
                '    private const string FakeIdentity = """'
                "internal readonly record struct ProcessIdentity("
                'int Pid, long Created, uint SessionId, string ImageName);""";',
                test_name,
            )

    def test_cleanup_forwarding_accepts_equivalent_syntax(self):
        old_stop = (
            "        public static CleanupResult Stop(CleanupTargets targets, "
            "Func<ProcessIdentity, bool?> isAlive,\n"
            "            Action<ProcessIdentity> terminate, string stage, string correlation) =>\n"
            "            ScriptTaskProcess.TaskCleanupService.Stop("
            "targets.Kernel, id => isAlive(id), id => terminate(id),\n"
            "                stage, correlation);"
        )
        block_stop = (
            "        public static CleanupResult Stop(CleanupTargets targets, "
            "Func<ProcessIdentity, bool?> isAlive,\n"
            "            Action<ProcessIdentity> terminate, string stage, string correlation)\n"
            "        {\n"
            "            // Equivalent block-bodied forwarding.\n"
            "            return ScriptTaskProcess.TaskCleanupService.Stop(\n"
            "                targets.Kernel,\n"
            "                id => /* keep */ isAlive(id),\n"
            "                id => terminate(id),\n"
            "                stage,\n"
            "                correlation);\n"
            "        }"
        )
        old_verify = (
            "        internal static bool VerifyEmpty(CleanupTargets targets, "
            "Func<ProcessIdentity, bool?> isAlive, string correlation) =>\n"
            "            ScriptTaskProcess.TaskCleanupService.VerifyEmpty("
            "targets.Kernel, id => isAlive(id), correlation);"
        )
        block_verify = (
            "        internal static bool VerifyEmpty(CleanupTargets targets, "
            "Func<ProcessIdentity, bool?> isAlive,\n"
            "            string correlation)\n"
            "        {\n"
            "            /* Equivalent wrapped return. */\n"
            "            return (ScriptTaskProcess.TaskCleanupService.VerifyEmpty(\n"
            "                targets.Kernel,\n"
            "                id => isAlive(id),\n"
            "                correlation));\n"
            "        }"
        )
        old_terminate = (
            "        public void Terminate(ProcessIdentity id) => _inner.Terminate(id);"
        )
        block_terminate = (
            "        public void Terminate(ProcessIdentity id)\n"
            "        {\n"
            "            // Equivalent this-qualified forwarding.\n"
            "            this._inner.Terminate(id);\n"
            "        }"
        )
        changed = self.runner
        for old, new in (
            (old_stop, block_stop),
            (old_verify, block_verify),
            (old_terminate, block_terminate),
        ):
            self.assertEqual(changed.count(old), 1, old)
            changed = changed.replace(old, new)
        with patch.object(LocalScriptLifecycle, "runner", changed):
            self.test_process_kernel_is_extracted_and_script_runner_forwards()

    def test_fake_cleanup_code_inside_strings_is_ignored(self):
        decoy = (
            '            var decoy = """\n'
            "internal sealed class ExtraCleanupKernel { "
            "public static bool Stop(ProcessIdentity id) => id.Pid > 0; }\n"
            '""";\n'
            '            var interp = $"value={(flag ? "Stop()" : "Kill()")}";\n'
            "            _ = decoy;\n"
            "            _ = interp;\n"
        )
        changed = self.process.replace(
            "            var complete = true;",
            "            var complete = true;\n" + decoy,
            1,
        )
        self.assertNotEqual(changed, self.process)
        with patch.object(LocalScriptLifecycle, "process", changed):
            self.test_process_kernel_is_extracted_and_script_runner_forwards()

    def test_cleanup_forwarding_accepts_extended_equivalent_syntax(self):
        replacements = (
            (
                "        public static CleanupResult Stop(CleanupTargets targets, "
                "Func<ProcessIdentity, bool?> isAlive,\n"
                "            Action<ProcessIdentity> terminate, string stage, string correlation) =>\n"
                "            ScriptTaskProcess.TaskCleanupService.Stop("
                "targets.Kernel, id => isAlive(id), id => terminate(id),\n"
                "                stage, correlation);",
                "        public static CleanupResult Stop(CleanupTargets targets, "
                "Func<ProcessIdentity, bool?> isAlive,\n"
                "            Action<ProcessIdentity> terminate, string stage, string correlation)\n"
                "        {\n"
                "            return global::Yomori.Services.Scripting.ScriptTaskProcess."
                "TaskCleanupService.Stop(\n"
                "                correlation: correlation,\n"
                "                stage: stage,\n"
                "                terminate: proc => { terminate(proc); },\n"
                "                isAlive: alive => { return isAlive(alive); },\n"
                "                targets: targets.Kernel);\n"
                "        }",
            ),
            (
                "        internal static bool VerifyEmpty(CleanupTargets targets, "
                "Func<ProcessIdentity, bool?> isAlive, string correlation) =>\n"
                "            ScriptTaskProcess.TaskCleanupService.VerifyEmpty("
                "targets.Kernel, id => isAlive(id), correlation);",
                "        internal static bool VerifyEmpty(CleanupTargets targets, "
                "Func<ProcessIdentity, bool?> isAlive,\n"
                "            string correlation)\n"
                "        {\n"
                "            return global::Yomori.Services.Scripting.ScriptTaskProcess."
                "TaskCleanupService.VerifyEmpty(\n"
                "                correlation: correlation,\n"
                "                isAlive: alive => { return isAlive(alive); },\n"
                "                targets: targets.Kernel);\n"
                "        }",
            ),
            (
                "        public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt) =>\n"
                "            _inner.Track(item, observedAt) is { } id ? (ProcessIdentity)id : null;",
                "        public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt) =>\n"
                "            _inner.Track(observedAt: observedAt, item: item) is { } id ? (ProcessIdentity)id : null;",
            ),
            (
                "        public ProcessIdentity(int Pid, long Created, uint SessionId, string ImageName)\n"
                "            => _value = new ScriptTaskProcess.ProcessIdentity(Pid, Created, SessionId, ImageName);",
                "        public ProcessIdentity(int Pid, long Created, uint SessionId, string ImageName)\n"
                "            => _value = new global::Yomori.Services.Scripting.ScriptTaskProcess.ProcessIdentity("
                "ImageName: ImageName, SessionId: SessionId, Created: Created, Pid: Pid);",
            ),
            (
                "                identities.Select(id => (ScriptTaskProcess.ProcessIdentity)id), complete);",
                "                identities.Select(identity => { "
                "return (ScriptTaskProcess.ProcessIdentity)identity; }), complete: complete);",
            ),
            (
                "        private readonly ScriptTaskProcess.PinnedProcesses _inner = new(correlation);",
                "        private readonly ScriptTaskProcess.PinnedProcesses _inner = "
                "new(correlation: correlation);",
            ),
        )
        changed = self.runner
        for old, new in replacements:
            self.assertEqual(changed.count(old), 1, old)
            changed = changed.replace(old, new)
        with patch.object(LocalScriptLifecycle, "runner", changed):
            self.test_process_kernel_is_extracted_and_script_runner_forwards()

    def test_kernel_accepts_equivalent_lambda_syntax(self):
        replacements = (
            (
                "var hits = _owned.Values.Where(id => id == _root ? includeRoot : matches(id));",
                "var hits = _owned.Values.Where(identity => "
                "{ return identity == _root ? includeRoot : matches(identity); });",
            ),
            (
                "new ProcessIdentity(item.Pid, created, session, image)",
                "new ProcessIdentity(SessionId: session, ImageName: image, Pid: item.Pid, Created: created)",
            ),
        )
        changed = self.process
        for old, new in replacements:
            self.assertEqual(changed.count(old), 1, old)
            changed = changed.replace(old, new)
        with patch.object(LocalScriptLifecycle, "process", changed):
            self.test_process_kernel_is_extracted_and_script_runner_forwards()

    def test_in_memory_reverse_mutations_are_rejected(self):
        launcher = "foreach (var item in KeywordHelper.Normalize(task.LauncherProcess))"
        with self.subTest(mutation="display-name-fallback"):
            self.assert_mutation_is_detected(
                "runner", launcher,
                "if (ProcessHelper.LooksLikeImageName(task.Name)) "
                "AddUnique(launcherNames, task.Name.Trim());\n        " + launcher,
                "test_cleanup_plan_is_script_scoped_and_matches_whole_image_names")
        with self.subTest(mutation="disable-force-window-refresh"):
            self.assert_mutation_is_detected(
                "TaskProcessScope",
                "_windowSnapshotRefreshed = true;\n                Observe(force: true);",
                "_windowSnapshotRefreshed = true;\n                if (false) Observe(force: true);",
                "test_first_window_hit_is_task_evidence_but_not_a_termination_grant")
        with self.subTest(mutation="disable-complete-empty-branch"):
            self.assert_mutation_is_detected(
                "TaskProcessScope",
                "games is not null && TaskCleanupService.IsCompleteEmpty(targets)",
                "false && TaskCleanupService.IsCompleteEmpty(targets)",
                "test_empty_sets_need_complete_evidence_and_manual_wait_has_no_false_failure")

    def test_memory_cleanup_checks_execute_stop_and_window_refresh_paths(self):
        checks_source = source(WINUI / "tests/RunnerMemoryChecks/ScriptCleanupChecks.cs")
        checks = "".join(checks_source.split())
        ordered(checks, "CheckTaskProcessScopeIntegration();", "CheckParentSubtaskRun();", "new ScriptRunner.TaskProcessScope(",
                ".RecordWindowTargets(", ".Stop(", "ResolvesCleanupUnconfirmed(")
        parent = method(checks_source, "CheckParentSubtaskRun")
        ordered(parent, "new SubtaskRun(parentStop.Token)", "run.StartWorker(", "run.JoinWorker(task, Outcome.Continue,",
                "Check(normalJoined && cleanup.Failure is null", "run.JoinWorker(task, Outcome.StopAll, cleanup,",
                "Check(canceledJoined && cleanup.Failure is null && !parentStop.IsCancellationRequested,",
                "run.JoinWorker(task, Outcome.StopAll, failing,", "Check(joinedAfterCancelFailure && failing.Failure ==",
                "sticky.Record(first)", "run.JoinWorker(task, Outcome.Continue, sticky,", "Check(stickyCanceled && sticky.Failure == first,",
                "parentStop.Cancel()", "Check(linkedStop && cleanup.Failure is null,")
        self.assertIn("TaskKinds.Wait", checks)
        self.assertIn("TaskKinds.Finish", checks)

    def test_nonempty_memory_fixture_crosses_real_game_name_boundary(self):
        text = (WINUI / "tests/RunnerMemoryChecks/ScriptCleanupChecks.cs").read_text(encoding="utf-8-sig")

        def check_fixture(raw):
            scope = method(mask_csharp(raw), "CheckTaskProcessScopeIntegration")
            # This particular fixture must not pass configured .exe strings directly into the
            # normalized internal scope. Exercise the real configuration-to-cleanup route.
            case = scope[scope.index("varnonemptyAccess="):]
            ordered(case, "Liveness = _ => true,", "task.GameProcess = ;",
                    "scope.Begin(Root.Pid, LaunchedAt)", "Check(scope.Descendants.SequenceEqual([Game]),",
                    "var result = Yomori.Services.Scripting.ScriptTaskExitCleanup.CloseGamesAfterScriptExit(",
                    "task, correlation, (stage, games) => {",
                    "Check(games.SetEquals([]) && !games.Contains(),",
                    "return scope.Stop(stage, correlation, task, games);", "}, logs.Add);",
                    "Check(!result.Confirmed && ResolvesCleanupUnconfirmed(result),",
                    "Check(nonemptyAccess.Terminations.SequenceEqual([Game]) &&",
                    "nonemptyAccess.Probes.SequenceEqual([Game, Game]) && logs.Count == 1,")
            literals = method(mask_csharp(raw, keep_strings=True), "CheckTaskProcessScopeIntegration")
            literals = literals[literals.index("varnonemptyAccess="):]
            self.assertIn('task.GameProcess="gameclient.exe";', literals)
            self.assertIn('Check(games.SetEquals(["gameclient"])&&!games.Contains("gameclient.exe"),', literals)
            self.assertEqual(case.count("ScriptTaskExitCleanup.CloseGamesAfterScriptExit("), 1)
            self.assertEqual(case.count("scope.Stop("), 1)

        check_fixture(text)
        for before, after in (
            ('task.GameProcess = "gameclient.exe";', 'task.GameProcess = "gameclient";'),
            ('return scope.Stop(stage, correlation, task, games);',
             'return scope.Stop(stage, correlation, task, Games("gameclient.exe"));'),
            ('Check(!result.Confirmed && ResolvesCleanupUnconfirmed(result),\n'
             '                "Non-empty live target evidence must remain unconfirmed.");',
             'Check(result.Confirmed, "Non-empty live target evidence must remain unconfirmed.");'),
            ('nonemptyAccess.Terminations.SequenceEqual([Game])', 'nonemptyAccess.Terminations.Contains(Game)'),
        ):
            with self.subTest(mutation=before):
                self.assertEqual(text.count(before), 1)
                with self.assertRaises(AssertionError):
                    check_fixture(text.replace(before, after))

    def test_manual_stop_limits_configured_hits_to_the_execution_session(self):
        compact = "".join(self.runner.split())
        ordered(compact, "internal static bool IsSharedHostProcess(string? imageName)",
                "var bare = ProcessHelper.BareImageName(imageName);",
                "SharedHostProcesses.Any(host => string.Equals(ProcessHelper.BareImageName(host), bare,")
        ordered(compact, "internal static bool IsSameTaskSessionCandidate(ProcessIdentity identity, uint sessionId) =>",
                "!IsSharedHostProcess(identity.ImageName) && identity.SessionId == sessionId")
        ordered(compact, "internal static bool IsManualStopTarget(ProcessIdentity identity, uint executionSession, bool explicitDirect) =>",
                "!IsSharedHostProcess(identity.ImageName)", "explicitDirect || identity.SessionId == executionSession")
        collect = method(self.runner, "CaptureStopTargets")
        ordered(collect, "NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var executionSession)",
                "foreach (var task in tasks)", "requested.UnionWith(FindCleanupWindowPids(",
                "var direct = directPids.Contains(item.Pid)", "IsManualStopTarget(identity.Value, executionSession, direct)")
        self.assertNotIn("SharedHostProcesses.Contains(", collect)

    def test_first_window_hit_is_task_evidence_but_not_a_termination_grant(self):
        core = method(self.runner, "RunOneTaskCore")
        ordered(core, "var progress = new ScriptMonitorPolicy.Progress()",
                "var observation = progress.Observe(present, complete, exitCode is not null, monitorOkWindow, now, timeoutSeconds)",
                "if (observation.FirstPresent)", "LearnMonitorImageNames(task, windowDiagnostics.Id, scope)")
        learn = method(self.runner, "LearnMonitorImageNames")
        ordered(learn, "ProcessHelper.WindowPidsByKeyword(keyword, out var complete, monitorId)",
                "scope.RecordWindowTargets(pids, complete)")
        record = method(self.TaskProcessScope, "RecordWindowTargets")
        ordered(record, "var candidates = pids.ToArray();", "_complete &= complete;", "if (tracker is null)",
                "_complete = false;", "if (!_windowSnapshotRefreshed && NeedsForcedWindowRefresh(candidates, _snapshot, Excluded))",
                "_windowSnapshotRefreshed = true;", "Observe(force: true);", "var observedAt = _snapshotObservedAt;",
                "ResolveWindowTargetEvidence(pid, _snapshot, Excluded, _access.Track,",
                "if (incomplete)", "_complete = false", "FailureLog.Write(",
                "if (!identity.HasValue) continue;", "_windowTargets.Add(identity.Value)")
        self.assertIn("_windowSnapshotRefreshed=true;Observe(force:true);", record)
        self.assertNotIn("hits.TryAdd", record)
        self.assertNotIn("_tracker.Observe", record)
        refresh = method(self.runner, "NeedsForcedWindowRefresh")
        ordered(refresh, "if (pid <= 0 || pid == Environment.ProcessId || excluded(pid)) continue;",
                "if (!present.Contains(pid)) return true;", "return false;")
        resolve = block(self.runner, self.runner.index("ResolveWindowTargetEvidence(", self.runner.index("internal static (ProcessIdentity? Target")))
        ordered(resolve, "if (pid <= 0 || excluded(pid)) return (null, false);",
                "if (item is null) return (null, true);", "if (IsSharedHostProcess(item.Name)) return (null, false);",
                "var identity = identify(item, observedAt);", "if (identity is null) return (null, true);",
                "IsSameTaskSessionCandidate(identity.Value, sessionId)", "return (identity.Value, false);")
        ordered(method(self.TaskProcessScope, "AccountedFor"),
                "AreTaskEvidenceTargetsAccounted(_windowTargets, id => tracker.Owns(id), _access.IsAlive)")
        ordered("".join(self.runner.split()), "internal static bool AreTaskEvidenceTargetsAccounted(",
                "if (accounted(id)) continue;", "if (isAlive(id) is not false) return false;", "return true;")
        self.assertNotIn("_windowTargets", method(self.TaskProcessScope, "Stop"))

    def test_unknown_observations_do_not_fall_through_to_the_empty_report(self):
        report = method(self.manual_stop, "ReportCleanupResult")
        failed = branch(report, "(!complete || !remainingComplete || remainingCount != 0)")
        ordered(failed, "FailureLog.Write(", "return new CleanupResult(false, scopeLabel, correlation);")
        self.assertTrue(report.endswith("returnnewCleanupResult(true,scopeLabel,correlation);"))
        self.assertEqual(report.count("newCleanupResult(true,"), 1)
        ordered(method(self.runner, "FindCleanupWindowPids"), "WindowPidsByKeyword(keyword, out complete,",
                "WindowPidsByKeyword(stripped, out var fallbackComplete,", "complete &= fallbackComplete;")

    def test_stopped_queue_returns_before_local_shutdown(self):
        run = method(self.runner, "RunCore")
        ordered(branch(run, "(outcome != RunOutcome.Continue)"), "stopped = true;", "break;")
        stopped = branch(run, "(stopped)")
        ordered(stopped, "_stopCancellation.Cancel()", "if (_stopRequested)", "CleanupForStop()", "RaiseFinished(EndReason.Stopped)", "return;")
        self.assertEqual(stopped.count("CleanupForStop("), 1)
        ordered(branch(stopped, "(_stopRequested)"), "var stopCleanup = CleanupForStop()", "if (!stopCleanup.Confirmed)",
                "SessionFinishOverride = SessionFinishModes.Keep", "MarkTaskError(")
        self.assertNotIn("_stopRequested=", stopped)
        self.assertEqual(run.count("InvokeSafely(ShutdownPrompt,"), 1)
        ordered(run, "outcome = RunOneTask(", "if (outcome != RunOutcome.Continue)", "if (stopped)",
                "if (_shutdownAfterDone)", "InvokeSafely(ShutdownPrompt,")

    def test_child_failure_interrupts_wait_pause_relay_monitor_and_delayed_enter(self):
        self.assertEqual(method(self.runner, "RunWaitTask"),
                         "returnScriptTaskStepService.RunWaitTask(task,step,_preWaitDoneForOrder,"
                         "()=>_stopRequested,WaitPoll,Log,RaiseStatus);")
        ordered(method(self.steps, "RunWaitTask"), "WaitPoll(seconds * 1000, task.HasEnabledSubtasks ? step.Cleanup : null)",
                "if (step.Cleanup.Failure is not null)", "return RunOutcome.CleanupUnconfirmed;", "if (stopRequested())")
        ordered(method(self.runner, "WaitPoll"), "while (cleanup.Failure is null)", "_stopSignal.Wait((int)Math.Min(remaining, 250))")
        ordered(method(self.runner, "WaitIfPaused"), "while (_pauseRequested && !_stopRequested && cleanup?.Failure is null)")
        confirmation = source(APP / "Services/Scripting/ScriptLaunchConfirmation.cs")
        ordered(method(self.runner, "ConfirmLaunchSuccess"),
                "ScriptLaunchConfirmation.ConfirmLaunchSuccess(", "() => _stopRequested || cleanup.Failure is not null",
                "() => WaitIfPaused(cleanup)", "milliseconds => WaitPoll(milliseconds)", "PollTrackedProcess",
                "force => scope.Observe(force)", "IsMonitorPresent", "ProcessNamesForTask", "Log", "MarkTaskError")
        for name in ("ConfirmLaunchSuccess", "TryConfirmRelayLaunch"):
            ordered(method(confirmation, name), "waitIfPaused()", "if (interrupted())", "return false;")
        ok_worker = method(confirmation, "WaitForOkWorker")
        ordered(ok_worker, "while (elapsedSeconds() < LaunchRelayGraceSeconds)",
                "if (interrupted()) break;", "var worker = probe()", "endObservation()", "if (worker is not null) return worker;",
                "waitPoll(100)", "return null;")
        core = method(self.runner, "RunOneTaskCore")
        ordered(core, "ScriptLaunchConfirmation.WaitForOkWorker(", "() => stopwatch.Elapsed.TotalSeconds",
                "() => _stopRequested || step.Cleanup.Failure is not null", "() => FindWorker(",
                "windowDiagnostics.EndObservation", "milliseconds => WaitPoll(milliseconds)", "if (worker is not null)",
                "if (!confirmed && !_stopRequested && step.Cleanup.Failure is null)", "MarkTaskError(",
                "ConfirmLaunchSuccess(", "windowDiagnostics, step.Cleanup)",
                "if (step.Cleanup.Failure is not null) return FinishUnconfirmed();", "if (!confirmed)",
                "SchedulePressEnter(task.ConfirmEnterDelaySeconds, name, step.Cleanup)", "while (true)",
                "WaitIfPaused(step.Cleanup)", "if (step.Cleanup.Failure is not null) return FinishUnconfirmed();",
                "if (_stopRequested)", "PollTrackedProcess(process)", "if (timeoutSeconds > 0")
        ordered(method(self.runner, "SchedulePressEnterAsync"), "await Task.Delay(",
                "if (_stopRequested || cleanup.Failure is not null || _stopCancellation.IsCancellationRequested)",
                "return;", "ProcessHelper.PressEnter()")

    def test_cleanup_failure_has_one_abnormal_completion_and_never_advances(self):
        run = method(self.runner, "RunCore")
        failed = branch(run, "(outcome == RunOutcome.CleanupUnconfirmed)")
        ordered(run, "s_taskThreadSlots.Release()", "if (outcome == RunOutcome.CleanupUnconfirmed)",
                "if (step.Completion is { } done)", "index++;", "if (outcome != RunOutcome.Continue)",
                "if (stopped)", "if (_shutdownAfterDone)")
        ordered(failed, "step.Cleanup.Failure!", "step.Completion?.ElapsedSeconds", "SessionFinishOverride = SessionFinishModes.Keep;",
                "_stopCancellation.Cancel()", "MarkTaskError(message, task.DisplayName)", "RaiseStatus(status)",
                "_stats.AddRecord(task.DisplayName, elapsed, status,", "RaiseTaskCompleted(task.DisplayName, index + 1, total, elapsed, status, abnormal: true)",
                "SaveAbnormalReport()", "SaveStatsQuietly(", "RaiseFinished(EndReason.CleanupUnconfirmed)", "return;")
        for forbidden in ("_stopRequested=", "RequestStop(", "CleanupForStop", "ShutdownPrompt", "index++", "RaiseProgress("):
            self.assertNotIn(forbidden, failed)
        for call in ("MarkTaskError(", "_stats.AddRecord(", "RaiseTaskCompleted(", "RaiseFinished("):
            self.assertEqual(failed.count(call), 1)
        raw = (APP / "Services/ScriptRunner.cs").read_text(encoding="utf-8-sig")
        # The UI interprets a status containing 停止 as manual cancellation.
        self.assertIn('const string status = "异常（进程清理未确认）";', raw)
        ordered(run, "finally", "StopAllExternalLogTails()", "QueueAllTrackedProcessesForDisposeIfFinished(markRunFinished: true)")

    def test_parent_stats_and_completion_are_deferred_until_cleanup_resolves(self):
        core = method(self.runner, "RunOneTaskCore").split("process=StartScript(", 1)[1]
        after_start = core.split("started();", 1)[1]
        for chunk in (after_start, method(self.runner, "RunWaitTask"), method(self.steps, "RunWaitTask"),
                      method(self.runner, "RunOneTask")):
            self.assertNotIn("RaiseTaskCompleted(", chunk)
            self.assertNotIn("_stats.AddRecord(", chunk)
        ordered(after_start, "if (!confirmed)", "step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, false,",
                "step.Completion = new(failedElapsed,", "if (task.WaitMode == WaitModes.FireAndContinue)",
                "step.Completion = new(0,", "RunOutcome FinishWithLog(", "step.Completion = new(elapsedDone, status, abnormal, status)",
                "if (_stopRequested)", "step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, false,")
        run = method(self.runner, "RunCore")
        done = branch(run, "(step.Completion is { } done)")
        self.assertEqual(done.count("RaiseTaskCompleted("), 1)
        self.assertEqual(done.count("_stats.AddRecord("), 1)
        ordered(run, "if (step.Completion is { } done)", "if (done.StatsStatus is not null)",
                "_stats.AddRecord(", "if (done.Status is not null)", "RaiseTaskCompleted(")

    def test_only_real_stop_can_add_queue_cleanup_to_unconfirmed_task(self):
        run = method(self.runner, "RunCore")
        ordered(branch(run, "(_stopRequested && outcome == RunOutcome.CleanupUnconfirmed)"),
                "step.Cleanup.Check(", "_correlation, CleanupForStop)")
        self.assertEqual(run.count("CleanupForStop"), 2)
        ordered(method(self.runner, "RequestStop"), "_stopRequested = true;", "_stopCancellation.Cancel()",
                "_stopSignal.Set()", "TerminateTrackedProcesses(")
        ordered(method(self.runner, "CleanupForStop"), "if (!_stopRequested) return new CleanupResult(false,",
                "_stopCleanupStarted = true;", "new List<IMonitoredProcess>(_currentProcesses)",
                "new List<TaskConfig>(_tasks)", "return CleanupProcessesForTasks(tasks, processes,")
        for name, owner in (("HandleTimeout", self.runner), ("HandleTimeout", self.timeout),
                            ("RunOneTask", self.runner),
                            ("RunOneTaskCore", self.runner), ("RunSubtasksAsync", self.subtask),
                            ("CloseGamesAfterScriptExit", self.runner),
                            ("CloseGamesAfterScriptExit", self.exit_cleanup)):
            body = method(owner, name)
            self.assertNotIn("CleanupForStop", body)
            self.assertNotIn("newList<TaskConfig>(_tasks)", body)
            self.assertNotIn("_stopRequested=", body)


class RemoteStallLifecycle(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # The log-tail implementation in the same file also declares finish().
        code = source(AGENT / "runner.rs")
        owner = re.search(r"\bimpl\s+Runner\s*\{", code)
        if not owner:
            raise AssertionError("Missing Runner implementation")
        cls.runner = block(code, owner.start(), compact=False)
        cls.session = source(AGENT / "session.rs")

    def test_stall_cleanup_failure_retains_job_and_pending_worker(self):
        stall = branch(method(self.runner, "run_one_task"), "outcome == RunOutcome::StallClaimed")
        ordered(stall, "j.seal()", "job.cleanup()", "if !w.is_finished()", "result = Err(",
                "if !job.as_ref().is_some_and(|j|j.complete())", "result = Err(", "if result.is_err()")
        ordered(branch(stall, "result.is_err()"), "*self.blocked.lock().unwrap() = Some((job.clone(),worker.take()))",
                "return RunOutcome::CleanupUnconfirmed;")

    def test_unconfirmed_cleanup_keeps_session_and_exits_before_next_task_or_shutdown(self):
        queue = method(self.runner, "run_inner")
        guard = "matches!(outcome, RunOutcome::CleanupUnconfirmed | RunOutcome::ReplayFailed | RunOutcome::WorkspaceCleanupFailed)"
        ordered(branch(queue, guard), "session_finish = finish_mode::KEEP;", "return self.finish(")
        self.assertEqual(queue.count("schedule_shutdown("), 1)
        ordered(queue, "let outcome = self.run_one_task(", "if " + guard, "index += 1;",
                "if self.config.shutdown_after_done", "schedule_shutdown(")
        ordered(method(self.runner, "finish"), "let session_finish = self.state.lock().unwrap().session_finish;",
                "RunSummary {", "session_finish }")
        ordered(method(self.session, "finish_session"), "match summary.session_finish",
                "task::finish_mode::LOGOFF =>", "wts::logoff()", "_ =>", "return;")

    def test_agent_rejects_new_commands_while_stalled_work_remains(self):
        barrier = method(self.runner, "has_stall_barrier")
        ordered(barrier, "j.as_ref().is_some_and(|j|j.empty()) && w.as_ref().is_none_or(|w|w.is_finished())",
                "*blocked = None", "blocked.is_some()")
        start = method(self.session, "start_command")
        ordered(start, "shared.stalled.lock()", "r.has_stall_barrier()", "if blocked", "shared.busy.swap(",
                "runner.run(specs)", "if runner.has_stall_barrier()", "*blocked = Some(runner.clone())",
                "finish_session(&shared_for_task, &summary, &id)")
        ordered(branch(start, "blocked"), "Frame::Ack{id, ok:false}", "return;")

    def test_controller_keeps_the_surface_when_stall_cleanup_is_unconfirmed(self):
        host = source(APP / "ViewModels/MainViewModel.cs")
        self.assertIn("snapshot is not null && !session.PreserveStallSession && !result.Stopped && !result.Abnormal", host)
        self.assertIn("PublishSessionCompletion(session, result.Summary, correlation, finishMode)", host)
        publish = method(host, "PublishSessionCompletion")
        ordered(publish, "ScheduleSurfaceReleaseAfterFinish(session, finishMode, commandId)")
        release = method(host, "ScheduleSurfaceReleaseAfterFinish")
        ordered(branch(release, "(mode == SessionFinishModes.Keep)"), "return;")


class CaptureBoundary(unittest.TestCase):
    """P10: screenshots follow raw rule errors, never model output or old flags."""

    @classmethod
    def setUpClass(cls):
        cls.script = source(APP / "Services/ScriptRunner.cs")
        cls.raw_script = (APP / "Services/ScriptRunner.cs").read_text(encoding="utf-8-sig")
        cls.runner = source(AGENT / "runner.rs")
        cls.raw_runner = (AGENT / "runner.rs").read_text(encoding="utf-8-sig")
        owner = re.search(r"\bimpl\s+Runner\s*\{", cls.runner)
        if not owner:
            raise AssertionError("Missing Runner implementation")
        cls.remote = block(cls.runner, owner.start(), compact=False)
        cls.session = source(AGENT / "session.rs")

    def assert_local_rule_capture_only(self):
        read = method(self.script, "ReadExternalLog")
        ordered(
            read,
            "if (!final && state.Tail.RawErrorCaptureId is { Length: > 0 } rawCaptureId)",
            "RequestLogErrorScreenshot(state, rawCaptureId);",
            "foreach (var line in lines) EmitExternalLogLine(state.Task, line);",
            "foreach (var tick in state.Tail.Tick()) EmitExternalLogLine(state.Task, tick);",
        )
        self.assertEqual(read.count("RequestLogErrorScreenshot("), 1)
        for forbidden in (
            "AnalysisErrors", "AnalysisModel", "TaskLogModel", "CanCaptureError",
            "captureModelErrors", "_analyzeModelErrors", "Guid.NewGuid",
        ):
            self.assertNotIn(forbidden, read)
        self.assertNotRegex(read, r"(?<!Raw)ErrorCaptureId")

        request = method(self.script, "RequestLogErrorScreenshot")
        self.assertNotIn("fromModel", request)
        ordered(
            request,
            "state.ScreenshotProcess is null || _stopRequested",
            "ExternalLogFilter.StartsScreenshotErrorGroup(state.LastLogErrorAt, now)",
            "Interlocked.CompareExchange(ref _logErrorShotBusy, 1, 0)",
            "_lastLogErrorShotAt is { } shotAt && started - shotAt < 2000",
            "started - now >= 2000",
            "_currentProcesses.Contains(process)",
            "process.Poll() is not null",
            "CaptureTaskScreenshot(",
        )
        self.assertNotIn('"model_log_error"', self.raw_script)
        self.assertNotIn("fromModel", self.raw_script)
        self.assertNotIn("_captureModelErrors", self.raw_script)
        self.assertIn("bool enableLogErrorScreenshot = false, bool captureModelErrors = false",
                      self.raw_script)
        self.assertIn('CaptureTaskScreenshot(state.Task.DisplayName, "raw_log_error", captureId);',
                      re.sub(r"\s+", " ", self.raw_script))

    def assert_rust_rule_capture_only(self):
        start = method(self.remote, "start_log_tail")
        ordered(
            start,
            "track_capture_baseline: self.config.log_error_screenshot_enabled()",
            "detect_raw_errors: self.config.log_error_screenshot_enabled()",
        )
        self.assertNotIn("!self.config.enable_model_log_error_screenshot", start)

        pump = method(self.remote, "pump_logs")
        ordered(
            pump,
            "let raw_capture_id = if line.raw_error && entry.screenshot_pid.is_some()",
            "raw_errors.push((entry.token, entry.task.clone(), id.clone()));",
            "batch.push((entry.task.clone(), line, raw_capture_id));",
            "for (token, name, capture_id) in raw_errors",
            "self.queue_log_error_shot(token, name, capture_id);",
        )
        for forbidden in ("line.fresh", "capture_tail", "AnalysisErrors", "AnalysisModel"):
            self.assertNotIn(forbidden, pump)

        frame = method(self.remote, "send_log_frame")
        self.assertIn("capture_tail:0,", frame)
        self.assertNotIn("capture_tail,", frame)
        self.assertNotIn("capture_tail", method(self.remote, "send_external_log_line"))
        # CaptureLogError remains an inbound protocol frame, and Rust never sends it.
        self.assertNotIn("Frame::CaptureLogError", self.runner)
        self.assertIn("Frame::CaptureLogError", self.session)
        ordered(
            method(self.remote, "request_log_error_shot"),
            "self.config.log_error_screenshot_enabled()",
            "self.queue_log_error_shot(token, name, capture_id);",
        )

    def test_local_rule_screenshot_ignores_model_results_and_old_switch(self):
        self.assert_local_rule_capture_only()

    def test_rust_agent_does_not_emit_model_screenshot_signal(self):
        self.assert_rust_rule_capture_only()

    def assert_mutation_rejected(self, attribute, old, new, check):
        original = getattr(CaptureBoundary, attribute)
        self.assertEqual(original.count(old), 1, old)
        changed = original.replace(old, new)
        self.assertNotEqual(original, changed)
        with patch.object(CaptureBoundary, attribute, changed):
            with self.assertRaises(AssertionError):
                check()

    def test_capture_boundary_reverse_mutations_are_rejected(self):
        with self.subTest(mutation="local-model-branch-reintroduced"):
            self.assert_mutation_rejected(
                "script",
                "RequestLogErrorScreenshot(state, rawCaptureId);",
                "if (line.CanCaptureError && line.AnalysisErrors.Count != 0 && "
                "TaskLogModel.IsCurrentAnalysis(line.AnalysisModelIdentity, line.AnalysisModelGeneration)) "
                "{ var id = Guid.NewGuid().ToString(\"N\")[..12]; "
                "if (RequestLogErrorScreenshot(state, id, fromModel: true)) line.ErrorCaptureId = id; } "
                "RequestLogErrorScreenshot(state, rawCaptureId);",
                self.assert_local_rule_capture_only,
            )
        with self.subTest(mutation="local-old-switch-gates-rule-capture"):
            self.assert_mutation_rejected(
                "script",
                "RequestLogErrorScreenshot(state, rawCaptureId);",
                "if (_analyzeModelErrors) RequestLogErrorScreenshot(state, rawCaptureId);",
                self.assert_local_rule_capture_only,
            )
        with self.subTest(mutation="local-model-capture-stage-restored"):
            self.assert_mutation_rejected(
                "raw_script",
                '"raw_log_error"',
                '"model_log_error"',
                self.assert_local_rule_capture_only,
            )
        with self.subTest(mutation="rust-raw-errors-gated-by-model-flag"):
            self.assert_mutation_rejected(
                "remote",
                "detect_raw_errors: self.config.log_error_screenshot_enabled(),",
                "detect_raw_errors: self.config.enable_log_error_screenshot && "
                "!self.config.enable_model_log_error_screenshot,",
                self.assert_rust_rule_capture_only,
            )
        with self.subTest(mutation="rust-model-capture-tail-restored"):
            self.assert_mutation_rejected(
                "remote",
                "batch.push((entry.task.clone(), line, raw_capture_id));",
                "let capture_tail = if line.fresh && !line.raw_error && "
                "entry.screenshot_pid.is_some() { entry.token } else { 0 }; "
                "batch.push((entry.task.clone(), line, raw_capture_id));",
                self.assert_rust_rule_capture_only,
            )
        with self.subTest(mutation="rust-capture-tail-nonzero"):
            self.assert_mutation_rejected(
                "remote",
                "capture_tail: 0,",
                "capture_tail: entry.token,",
                self.assert_rust_rule_capture_only,
            )


if __name__ == "__main__":
    unittest.main()
