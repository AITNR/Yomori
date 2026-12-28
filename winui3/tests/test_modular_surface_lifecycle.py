"""Offline P7 source checks. No claim about live pixels, GPU lifetime or process exit."""

from functools import cache
from itertools import product
import re
import unittest

if __package__:
    from . import verify_tasks_script_settings as cs
else:
    import verify_tasks_script_settings as cs


PAGE = "Views/RdpMultiViewPage.xaml.cs"
CHANNEL_PAGE = "Views/RdpChannelPage.xaml.cs"
CHANNEL_WINDOW = "Views/RdpChannelWindow.cs"
FULLSCREEN = "Views/RdpFullScreenCoordinator.cs"
FULLSCREEN_WINDOW = "Views/RdpFullScreenWindow.cs"
SWAP = "Views/RdpMultiViewPage.Swap.cs"
VIEW = "Views/RdpView.xaml.cs"
CAPTURE_VIEW = "Views/MstscaxCaptureView.xaml.cs"
CLIENT = "Services/RdpEmbeddedClient.cs"
OBSERVATION = "Services/RdpEmbeddedClient.PreviewStall.cs"
TAP = "Services/RdpPreviewStallTap.cs"
ACTIVEX = "Services/MstscaxSurface.cs"
WGC = "Services/MstscaxCaptureSession.cs"
D3D = "Services/RdpD3DRenderer.cs"
DIRECT = "Services/DirectGpuPresentation.cs"
STATE = "Services/SurfaceState.cs"
COORDINATOR = "Services/SurfaceCoordinator.cs"
LEASE = "Services/SurfaceWindowLease.cs"
VM = "ViewModels/MainViewModel.cs"


@cache
def source(file):
    return cs.read_text(cs.APP / file)


def check(file, method, *steps, under=None, absent=(), texts=None):
    """Match executable fragments within one declaration, ignoring comments and formatting."""
    where = f"{file} / {method}"
    raw = texts.get(file, source(file)) if texts else source(file)
    code = cs.mask_csharp(cs.method_body(raw, method))
    compact = "".join(code.split())
    if under:
        where += f" / {under}"
        marker = "".join(under.split()) + "{"
        start = compact.find(marker)
        if start < 0:
            raise AssertionError(f"{where}: missing block")
        opening = start + len(marker) - 1
        end = cs.matching_delimiter(compact, opening, "{", "}")
        if end < 0:
            raise AssertionError(f"{where}: unbalanced block")
        compact = compact[opening + 1:end]
    cs.require_in_order(compact, *("".join(step.split()) for step in steps), where=where)
    for fragment in absent:
        if "".join(fragment.split()) in compact:
            raise AssertionError(f"{where}: unexpected {fragment}")


def compact_source(file, keep_strings=False):
    return "".join(cs.mask_csharp(source(file), keep_strings=keep_strings).split())


def method_compact(file, method, texts=None):
    raw = texts.get(file, source(file)) if texts else source(file)
    return "".join(cs.mask_csharp(cs.method_body(raw, method)).split())


def first_frame_state_guard(texts=None):
    def expect(file, method, *steps, under=None, absent=()):
        check(file, method, *steps, under=under, absent=absent, texts=texts)

    coordinator = texts.get(COORDINATOR, source(COORDINATOR)) if texts else source(COORDINATOR)
    for signature in (
        "internal bool SetFirstFrame(SurfaceMountToken token, SurfaceFirstFrameState state)",
        "internal bool CommitPresent(SurfaceMountToken token, SurfacePresentationMode mode,",
        "internal bool MarkFirstFrameUnavailable(SurfaceMountToken token)",
        "internal bool InvalidateFrameEvidence(SurfaceMountToken token)",
    ):
        cs.require(signature in coordinator, f"Services/SurfaceCoordinator.cs: missing {signature}")

    expect(WGC, "Bind",
           "_mountLease.Mount(null, _channelId, SessionInstance, SurfaceIdentity.ForWindow(panel),",
           "SurfacePresentationMode.MstscaxCapture")
    expect(COORDINATOR, "MountCore", "FirstFrameState = SurfaceFirstFrameState.Waiting")

    expect(WGC, "PresentPending",
           "_swapChain.Present(0, PresentFlags.None)",
           "result.CheckError()",
           "var firstForChain = !_swapChainAttached;",
           "if (firstForChain)",
           "SetPanelSwapChain(_swapChain.NativePointer)",
           "_swapChainAttached = true;",
           "var committed = !result.Failure;",
           "var sequence = Interlocked.Increment(ref _frames);",
           "if (committed)",
           "_surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, sequence)",
           "if (firstForChain)",
           "StopFirstFrameTimer()",
           "Notify(FramePresented,")
    expect(WGC, "PresentPending", absent=("CommitPresent(",), under="if (firstForChain)")
    cs.require(method_compact(WGC, "PresentPending", texts).count("_surfaceState.CommitPresent(") == 1,
               "WGC PresentPending must commit after exactly one successful Present and takeover")

    expect(WGC, "OnFrameArrived",
           absent=("CommitPresent(", "SetFirstFrame(", "MarkFirstFrameUnavailable("))
    first_frame_timeout_identity_guard(texts)
    expect(WGC, "OnFirstFrameTimeout",
           "_firstFrameLate = true",
           "Record(acquired == 0",
           absent=("Fault(", "StopCapture(", "Disconnect(", "SetFallback(", "FallbackAsync(",
                   "MarkFallbackOffered(", "MarkFallbackOutcome(", "OfferFreeRdpFallbackAsync(", "SetCapture(", "Release(",
                   "CommitPresent(", "InvalidateFrameEvidence("))
    timeout = method_compact(WGC, "OnFirstFrameTimeout", texts)
    allowed = tuple("".join(item.split()) for item in (
        "_surfaceState.MarkFirstFrameUnavailable(_surfaceMount)",
        "_surfaceState.SetFirstFrame(_surfaceMount, SurfaceFirstFrameState.Unavailable)",
    ))
    matched = [item for item in allowed if item in timeout]
    if len(matched) != 1:
        raise AssertionError("WGC timeout must write exactly one first-frame Unavailable state")
    remaining = timeout.replace(matched[0], "", 1)
    if timeout.index("_firstFrameLate=true") > timeout.index(matched[0]):
        raise AssertionError("WGC timeout must write Unavailable after its current-frame guard")
    for forbidden in ("MarkFirstFrameUnavailable(", "SetFirstFrame(", "CommitPresent(", "InvalidateFrameEvidence("):
        if forbidden in remaining:
            raise AssertionError(f"WGC timeout has unexpected first-frame mutation {forbidden}")

    expect(WGC, "Resize",
           "_captureRevision++",
           "_surfaceState.InvalidateFrameEvidence(_surfaceMount)",
           "DisposeResource(pending,")
    expect(COORDINATOR, "InvalidateFrameEvidence",
           "if (!MatchesLocked(token) || !_active) return false;",
           "FirstFrameState = SurfaceFirstFrameState.Waiting",
           "LastFrameSequence = null",
           "LastPresentAt = null")

    expect(VIEW, "MarkPendingFirstFrame",
           "_pendingFirstFrame = true",
           "_pendingFirstFrameTries = 0",
           "_endingOverlayShown = false",
           "_surfaceCoordinator.SetFirstFrame(_surfaceMount, SurfaceFirstFrameState.Waiting)")
    expect(VIEW, "MarkFrameUnavailable",
           "PendingFirstFrameMaxTries",
           "_pendingFirstFrame = false",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "FailureLog.Write(",
           "ShowOverlay(",
           absent=("Disconnect(", "Fault(", "StopCapture(", "SetFallback(", "FallbackAsync(",
                   "CommitPresent("))
    mark_frame_unavailable_bound_guard(texts)
    expect(VIEW, "Connect",
           "var connected = _client.Connect(info)",
           "if (!connected) _surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "return connected;")
    expect(VIEW, "Connect",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "ShowOverlay(",
           "return false;",
           under="catch (Exception ex)")
    expect(VIEW, "EnsureRendererOnUi",
           "ReleaseRenderer(_surfaceMount)",
           "_d3dFailed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "ShowOverlay(",
           under="else",
           absent=("CommitPresent(",))
    expect(VIEW, "OnFrameArrived",
           "var sequence = System.Threading.Interlocked.Increment(ref _frameSeq)",
           absent=("CommitPresent(", "SetFirstFrame(", "MarkFirstFrameUnavailable(", "InvalidateFrameEvidence("))

    expect(VIEW, "OnPresentTick",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "return;",
           under="if (client.State is RdpClientState.Disconnected or RdpClientState.Failed)",
           absent=("CommitPresent(",))
    expect(VIEW, "OnPresentTick",
           "gpuBridge.NotifySoftwareRenderBlocked()",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "ShowOverlay(",
           under="if (RdpD3DRenderer.ShouldUseSoftware)",
           absent=("CommitPresent(",))
    expect(VIEW, "OnPresentTick",
           "stall?.Invalidate(this)",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "_surfaceCoordinator.SetFallback(_surfaceMount, SurfaceFallbackState.Unavailable)",
           "ShowOverlay(",
           under="if (gpuOutcome == DirectTickOutcome.Fatal)",
           absent=("CommitPresent(",))
    expect(VIEW, "OnPresentTick", "ShowOverlay(",
           under="if (gpuOutcome == DirectTickOutcome.Starting)",
           absent=("CommitPresent(", "MarkFirstFrameUnavailable("))
    expect(VIEW, "OnPresentTick", "return;",
           under="if (gpuOutcome == DirectTickOutcome.KeepLastFrame)",
           absent=("CommitPresent(", "MarkFirstFrameUnavailable("))
    expect(VIEW, "OnPresentTick",
           "_pendingFirstFrame = false",
           "_surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.DirectGpu,",
           "gpuBridge.LastPresentedSequence",
           "FramesRendered++",
           under="if (gpuPresented && gpuOutcome == DirectTickOutcome.NewDirectFrame)")
    expect(VIEW, "OnPresentTick", "return;",
           under="if (_d3dFailed || _avc444Failed)",
           absent=("CommitPresent(", "MarkFirstFrameUnavailable("))
    expect(VIEW, "OnPresentTick",
           "_d3dFailed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "FailureLog.Write(",
           "ShowOverlay(",
           under="if (!client.SupportsDirtyFrameCopy)",
           absent=("CommitPresent(",))
    expect(VIEW, "OnPresentTick",
           "_d3dFailed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "DiagnosticLog?.Invoke(",
           "ShowOverlay(",
           "return;",
           under="if (!dirtyRenderer.AttachDirtyClient(client))",
           absent=("CommitPresent(",))
    expect(VIEW, "OnPresentTick",
           "_phaseStats.RecordD3D(",
           "_presentedSeq = seq",
           "_pendingFirstFrame = false",
           "_surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.EmbeddedD3D, seq)",
           "FramesRendered++",
           under="if (dirtyResult == RdpDirtyPresentResult.Presented)")
    expect(VIEW, "OnPresentTick", "MarkFrameUnavailable();", "return;",
           under="if (dirtyResult == RdpDirtyPresentResult.NoFrame)",
           absent=("CommitPresent(",))
    expect(VIEW, "OnPresentTick",
           "dirtyRenderer.DetachDirtyClient(client)",
           "ReleaseRenderer(_surfaceMount)",
           "_d3dFailed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "ShowOverlay(",
           "return;")
    cs.require(method_compact(VIEW, "OnPresentTick", texts).count("_surfaceCoordinator.CommitPresent(") == 2,
               "RdpView OnPresentTick must commit only in DirectGpu and EmbeddedD3D success branches")

    expect(VIEW, "PresentAvc444",
           "if (result == 0)",
           "_avc444Failed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "return true;",
           "return false;",
           "if (result == 2)",
           "return true;",
           "if (result < 0)",
           "_avc444Failed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "ReleaseAvc444Presenter()",
           "return true;",
           "if (chain != _avc444SwapChain)",
           "RdpD3DRenderer.SetPanelSwapChain(PartPanel, chain)",
           "catch (Exception ex)",
           "_avc444Failed = true",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "return true;",
           "_phaseStats.RecordD3D(",
           "_presentedSeq = seq",
           "_pendingFirstFrame = false",
           "_surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.Avc444Direct, seq)",
           "FramesRendered++",
           "ClearEndingOverlay()")
    cs.require(method_compact(VIEW, "PresentAvc444", texts).count("_surfaceCoordinator.CommitPresent(") == 1,
               "RdpView PresentAvc444 must commit only after native Present and swap-chain binding succeed")

    success_soft = method_compact(VIEW, "AwaitSoftRenderAsync", texts)
    expect(VIEW, "AwaitSoftRenderAsync",
           "await operation",
           "state.IsRetired",
           "generation !=",
           "Read(ref _renderGeneration)",
           "!_mountLease.IsCurrent(mount)",
           "return;",
           "_presentedSeq = sequence",
           "_pendingFirstFrame = false",
           "_surfaceCoordinator.CommitPresent(mount, SurfacePresentationMode.EmbeddedSoftware, sequence)")
    expect(VIEW, "AwaitSoftRenderAsync",
           "state.PresentFailure.Report(ex)",
           "if (!state.IsRetired",
           "generation ==",
           "&& _mountLease.IsCurrent(mount)",
           "MarkFrameUnavailable();",
           under="catch (Exception ex)")
    cs.require(success_soft.count("_surfaceCoordinator.CommitPresent(") == 1,
               "RdpView soft rendering must commit only after the awaited presentation succeeds")

    expect(VIEW, "OnClientDisconnected",
           "if (!IsCurrentClient(client, generation))",
           "return;",
           "_surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Faulted)",
           "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)",
           "ReleaseAvc444Presenter()",
           "ShowOverlay(")
    ui_queue_current_client_guard(VIEW, "OnClientConnected", texts)
    ui_queue_current_client_guard(VIEW, "OnDesktopResized", texts)

    expect(COORDINATOR, "SetFirstFrame",
           "if (!MatchesLocked(token) || !_active) return false;",
           "if (state == SurfaceFirstFrameState.Presented) return false;",
           "if (_state.FirstFrameState == SurfaceFirstFrameState.Presented &&",
           "state is SurfaceFirstFrameState.Waiting or SurfaceFirstFrameState.Unavailable)",
           "return false;",
           "_state = _state with { FirstFrameState = state };")
    expect(COORDINATOR, "MarkFirstFrameUnavailable",
           "if (!MatchesLocked(token) || !_active) return false;",
           "if (_state.FirstFrameState == SurfaceFirstFrameState.Presented) return false;",
           "_state = _state with { FirstFrameState = SurfaceFirstFrameState.Unavailable };")
    commit_present_guard(texts)
    switch_presentation_guard(texts)
    expect(COORDINATOR, "MatchesLocked",
           "if (token.IsEmpty || _mountGeneration != token.MountGeneration ||",
           "_currentToken != token || _currentKey is not { } key)",
           "return false;",
           "ActiveByClient.TryGetValue(key, out var active)",
           "active.Coordinator == this",
           "active.Token == token")


def masked_method(file, method, texts=None):
    raw = texts.get(file, source(file)) if texts else source(file)
    body = cs.mask_csharp(cs.method_body(raw, method))
    return body[1:-1]


def strip_outer_parens(text):
    text = text.strip()
    while text.startswith("("):
        closing = cs.matching_delimiter(text, 0, "(", ")")
        if closing < 0:
            raise AssertionError("unbalanced C# expression")
        if closing != len(text) - 1:
            break
        text = text[1:-1].strip()
    return text


def normalize_expr(text):
    text = strip_outer_parens(text)
    text = re.sub(r"\s+", " ", text).strip()
    text = re.sub(r"\{\s*\}", "{}", text)
    text = re.sub(r"\s*([()\[\],.])\s*", r"\1", text)
    text = re.sub(r"\s*(\|\||&&|==|!=|<=|>=|\+\+|--|!|[<>+\-*/])\s*", r"\1", text)
    return text


def split_top_level(text, separator):
    parts = []
    start = 0
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    index = 0
    while index < len(text):
        char = text[index]
        if char in "([{":
            stack.append(char)
        elif char in ")]}":
            if not stack or stack.pop() != pairs[char]:
                raise AssertionError("unbalanced C# expression")
        if not stack and text.startswith(separator, index):
            parts.append(text[start:index])
            index += len(separator)
            start = index
            continue
        index += 1
    if stack:
        raise AssertionError("unbalanced C# expression")
    parts.append(text[start:])
    return [part.strip() for part in parts]


def skip_ws(code, index):
    while index < len(code) and code[index].isspace():
        index += 1
    return index


def statement_end(code, start):
    start = skip_ws(code, start)
    if start >= len(code):
        return start
    if code.startswith("if", start) and (
            start + 2 == len(code) or not (code[start + 2].isalnum() or code[start + 2] == "_")):
        opening = skip_ws(code, start + 2)
        if opening < len(code) and code[opening] == "(":
            closing = cs.matching_delimiter(code, opening, "(", ")")
            if closing < 0:
                raise AssertionError("unbalanced C# if condition")
            return statement_end(code, closing + 1)
    if code[start] == "{":
        closing = cs.matching_delimiter(code, start, "{", "}")
        if closing < 0:
            raise AssertionError("unbalanced C# block")
        return closing + 1
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    for index in range(start, len(code)):
        char = code[index]
        if char in "([{":
            stack.append(char)
        elif char in ")]}":
            if not stack or stack.pop() != pairs[char]:
                raise AssertionError("unbalanced C# statement")
        elif char == ";" and not stack:
            return index + 1
    raise AssertionError("unterminated C# statement")


def top_level_statements(code):
    statements = []
    index = 0
    while True:
        index = skip_ws(code, index)
        while index < len(code) and code[index] == ";":
            index = skip_ws(code, index + 1)
        if index >= len(code):
            return statements
        end = statement_end(code, index)
        statements.append((code[index:end].strip(), index, end))
        index = end


def parse_if(statement):
    statement = statement.strip()
    match = re.match(r"if\b\s*\(", statement)
    if not match:
        return None
    opening = statement.find("(", match.start())
    closing = cs.matching_delimiter(statement, opening, "(", ")")
    if closing < 0:
        raise AssertionError("unbalanced C# if condition")
    return statement[opening + 1:closing], statement[closing + 1:].strip()


def strip_block_body(text):
    text = text.strip()
    if text.startswith("{"):
        closing = cs.matching_delimiter(text, 0, "{", "}")
        if closing != len(text) - 1:
            raise AssertionError("unexpected tokens after guarded C# block")
        return text[1:closing]
    return text


def is_return_statement(body, expected):
    return "".join(strip_block_body(body).split()) == expected


def leading_if(code, context):
    end = statement_end(code, 0)
    parts = parse_if(code[:end])
    if parts is None:
        raise AssertionError(f"{context}: expected a leading C# if guard")
    return parts[0], parts[1], code[end:]


def locked_region(code):
    match = re.search(r"\block\s*\(", code)
    if not match:
        return 0, len(code)
    opening = code.find("(", match.start())
    closing = cs.matching_delimiter(code, opening, "(", ")")
    if closing < 0:
        raise AssertionError("unbalanced C# lock condition")
    brace = skip_ws(code, closing + 1)
    if brace >= len(code) or code[brace] != "{":
        raise AssertionError("missing C# lock body")
    end = cs.matching_delimiter(code, brace, "{", "}")
    if end < 0:
        raise AssertionError("unbalanced C# lock block")
    return brace + 1, end


def object_initializer_fields(code, opening):
    closing = cs.matching_delimiter(code, opening, "{", "}")
    if closing < 0:
        raise AssertionError("unbalanced C# object initializer")
    fields = {}
    for entry in split_top_level(code[opening + 1:closing], ","):
        if not entry:
            continue
        match = re.match(r"^([A-Za-z_]\w*)\s*=\s*(.+)$", entry, re.S)
        if not match:
            raise AssertionError(f"unsupported C# object initializer entry: {entry!r}")
        name = match.group(1)
        if name in fields:
            raise AssertionError(f"duplicate C# object initializer field: {name}")
        fields[name] = normalize_expr(match.group(2))
    return closing, fields


def state_assignments(code):
    pattern = re.compile(r"\b_state\s*=\s*[A-Za-z_]\w*\s+with\s*\{")
    found = []
    for match in pattern.finditer(code):
        opening = match.end() - 1
        closing, fields = object_initializer_fields(code, opening)
        found.append((match, opening, closing, fields))
    return found


def is_current_client_call(text):
    return normalize_expr(text) == "IsCurrentClient(client,generation)"


def is_negated_current_client(condition):
    normalized = normalize_expr(condition)
    call = "IsCurrentClient(client,generation)"
    if normalized == "!" + call or normalized == "!(" + call + ")":
        return True
    if normalized.endswith("==false") and is_current_client_call(normalized[:-len("==false")]):
        return True
    if normalized.startswith("false==") and is_current_client_call(normalized[len("false=="):]):
        return True
    pattern = re.search(r"\)is false$", normalized)
    if pattern and is_current_client_call(normalized[:pattern.start() + 1]):
        return True
    return False


def compact_expr(text):
    return "".join(normalize_expr(text).split())


def parse_boolean_formula(condition, context):
    text = strip_outer_parens(condition).strip()
    if not text:
        raise AssertionError(f"{context}: empty C# guard condition")
    for separator, kind in (("||", "or"), ("&&", "and")):
        parts = split_top_level(text, separator)
        if len(parts) > 1:
            if any(not part.strip() for part in parts):
                raise AssertionError(f"{context}: malformed C# guard condition {condition!r}")
            return kind, tuple(parse_boolean_formula(part, context) for part in parts)
    if text.startswith("!"):
        rest = text[1:].strip()
        if not rest or rest.startswith("="):
            raise AssertionError(f"{context}: malformed negation {condition!r}")
        return "not", parse_boolean_formula(rest, context)
    if text.startswith("("):
        closing = cs.matching_delimiter(text, 0, "(", ")")
        if closing != len(text) - 1:
            raise AssertionError(f"{context}: unsupported C# guard expression {condition!r}")
        return parse_boolean_formula(text[1:closing], context)
    return "atom", text


def evaluate_boolean_formula(formula, leaf, context):
    kind = formula[0]
    if kind == "atom":
        return leaf(formula[1])
    if kind == "not":
        value = evaluate_boolean_formula(formula[1], leaf, context)
        if value is None:
            return None
        cs.require(type(value) is bool, f"{context}: boolean negation requires a boolean")
        return not value
    if kind == "and":
        for child in formula[1]:
            value = evaluate_boolean_formula(child, leaf, context)
            if value is None:
                return None
            cs.require(type(value) is bool, f"{context}: && requires booleans")
            if not value:
                return False
        return True
    if kind == "or":
        for child in formula[1]:
            value = evaluate_boolean_formula(child, leaf, context)
            if value is None:
                return None
            cs.require(type(value) is bool, f"{context}: || requires booleans")
            if value:
                return True
        return False
    raise AssertionError(f"{context}: unsupported boolean AST node {kind}")


def unwrap_boolean_suffix(atom):
    compact = compact_expr(atom)
    for suffix, negate in (
            ("==true", False),
            ("==false", True),
            ("!=true", True),
            ("!=false", False),
            ("istrue", False),
            ("isfalse", True)):
        if len(compact) > len(suffix) and compact.endswith(suffix):
            return compact_expr(compact[:-len(suffix)]), negate
    return compact, False


def return_statement_value(body, context):
    compact = "".join(strip_block_body(body).split())
    if compact in ("return;", "returnfalse;", "returntrue;"):
        return compact
    if compact.startswith("return"):
        raise AssertionError(f"{context}: guard return must be a literal boolean or bare return")
    return None


def leading_if_returns(code, context):
    guards = []
    consumed = 0
    index = 0
    while True:
        index = skip_ws(code, index)
        if index >= len(code) or not code.startswith("if", index) or (
                index + 2 < len(code)
                and (code[index + 2].isalnum() or code[index + 2] == "_")):
            break
        end = statement_end(code, index)
        statement = code[index:end].strip()
        parts = parse_if(statement)
        if parts is None:
            break
        returned = return_statement_value(parts[1], context)
        if returned is None:
            break
        guards.append((parts[0], returned, end))
        consumed = end
        index = end
    return guards, code[consumed:]


def first_frame_timeout_identity_guard(texts=None):
    context = "MstscaxCaptureSession.cs / OnFirstFrameTimeout"
    guards, _ = leading_if_returns(masked_method(WGC, "OnFirstFrameTimeout", texts), context)
    cs.require(guards and all(result == "return;" for _, result, _ in guards),
               f"{context}: leading early-return guards required")
    formulas = [parse_boolean_formula(cond, context) for cond, _, _ in guards]
    for disposed, current_timer, attached, no_session in product((False, True), repeat=4):
        values = {"_disposed": disposed, "_swapChainAttached": attached,
                  "ReferenceEquals(sender,_firstFrameTimer)": current_timer,
                  "ReferenceEquals(_firstFrameTimer,sender)": current_timer,
                  "_sessionisnull": no_session, "_session==null": no_session,
                  "_sessionisnotnull": not no_session, "_session!=null": not no_session}

        def value(atom):
            name, negated = unwrap_boolean_suffix(atom)
            cs.require(name in values, f"{context}: unsupported condition {atom!r}")
            return not values[name] if negated else values[name]

        blocked = any(evaluate_boolean_formula(formula, value, context) for formula in formulas)
        cs.require(blocked == (disposed or not current_timer or attached or no_session),
                   f"{context}: stale callbacks must return, a current waiting callback must proceed")


def callback_generation_conditions(guard_conditions):
    read = r"(?:System\.Threading\.)?Volatile\.Read\(ref(?:this\.)?_renderGeneration\)"
    names = set()
    for condition in guard_conditions:
        compact = compact_expr(condition)
        for match in re.finditer(r"IsCurrentClient\(client,([A-Za-z_]\w*)\)", compact):
            names.add(match.group(1))
        for match in re.finditer(rf"([A-Za-z_]\w*)(?:==|!=){read}", compact):
            names.add(match.group(1))
        for match in re.finditer(rf"{read}(?:==|!=)([A-Za-z_]\w*)", compact):
            names.add(match.group(1))
    return names


def require_callback_generation_declaration(code, name, context):
    declarations = []
    for statement, _, _ in top_level_statements(code):
        match = re.match(rf"^(?:var|int)\s+{re.escape(name)}\s*=\s*(.+);$", statement, re.S)
        if match:
            declarations.append(match.group(1))
    cs.require(len(declarations) == 1,
               f"{context}: expected one local `{name}` generation capture")
    captured = compact_expr(declarations[0])
    cs.require(
        re.fullmatch(
            r"(?:System\.Threading\.)?Volatile\.Read\(ref(?:this\.)?_renderGeneration\)",
            captured,
        ) is not None,
        f"{context}: `{name}` must be read from the current `_renderGeneration`",
    )
    assignments = re.findall(
        rf"(?<![A-Za-z0-9_]){re.escape(name)}\s*(?:=(?!=)|\+=|-=|\+\+|--)", code
    )
    cs.require(len(assignments) == 1,
               f"{context}: `{name}` must not be reassigned after capture")


def evaluate_callback_condition(condition, generation, client_current, generation_current, context):
    read = r"(?:System\.Threading\.)?Volatile\.Read\(ref(?:this\.)?_renderGeneration\)"
    formula = parse_boolean_formula(condition, context)

    def leaf(atom):
        compact, negate = unwrap_boolean_suffix(atom)
        value = None
        if compact == "true":
            value = True
        elif compact == "false":
            value = False
        elif compact in ("ReferenceEquals(_client,client)", "ReferenceEquals(client,_client)"):
            value = client_current
        elif compact in ("_clientisnull",):
            value = not client_current
        elif compact == "clientisnull":
            value = False
        elif compact == "clientisnotnull":
            value = True
        elif re.fullmatch(rf"IsCurrentClient\(client,{re.escape(generation)}\)", compact):
            value = client_current and generation_current
        elif re.fullmatch(
                rf"{re.escape(generation)}=={read}|{read}=={re.escape(generation)}", compact):
            value = generation_current
        elif re.fullmatch(
                rf"{re.escape(generation)}!={read}|{read}!={re.escape(generation)}", compact):
            value = not generation_current
        if value is None:
            raise AssertionError(f"{context}: unsupported stale-client predicate {atom!r}")
        return not value if negate else value

    result = evaluate_boolean_formula(formula, leaf, context)
    cs.require(type(result) is bool, f"{context}: stale-client guard must be boolean")
    return result


def compare_mode_condition(condition, operator):
    parts = split_top_level(strip_outer_parens(condition), operator)
    if len(parts) != 2:
        return False
    operands = {normalize_expr(part) for part in parts}
    return operands == {"_state.PresentationMode", "mode"}


def is_mode_unchanged(condition):
    if compare_mode_condition(condition, "=="):
        return True
    compact = compact_expr(condition)
    if compact in (
        "_state.PresentationMode.Equals(mode)",
        "mode.Equals(_state.PresentationMode)",
    ):
        return True
    expression = strip_outer_parens(condition)
    return expression.startswith("!") and compare_mode_condition(expression[1:], "!=")


def is_mode_changed(condition):
    if compare_mode_condition(condition, "!="):
        return True
    compact = compact_expr(condition)
    if compact in (
        "_state.PresentationMode.Equals(mode)",
        "mode.Equals(_state.PresentationMode)",
    ):
        return False
    expression = strip_outer_parens(condition)
    return expression.startswith("!") and is_mode_unchanged(expression[1:])


def ui_queue_current_client_guard(file, method, texts=None):
    context = f"{file} / {method}"
    code = masked_method(file, method, texts)
    bodies = []
    for match in re.finditer(r"\bTryEnqueue\s*\(", code):
        opening = code.find("(", match.start())
        closing = cs.matching_delimiter(code, opening, "(", ")")
        if closing < 0:
            raise AssertionError(f"{context}: unbalanced TryEnqueue call")
        arguments = code[opening + 1:closing]
        arrow = arguments.find("=>")
        if arrow < 0:
            continue
        body_start = skip_ws(arguments, arrow + 2)
        if body_start >= len(arguments) or arguments[body_start] != "{":
            raise AssertionError(f"{context}: queued UI callback must be a block lambda")
        body_end = cs.matching_delimiter(arguments, body_start, "{", "}")
        if body_end < 0:
            raise AssertionError(f"{context}: unbalanced queued UI callback")
        bodies.append(arguments[body_start + 1:body_end])
    cs.require(len(bodies) == 1, f"{context}: expected one TryEnqueue UI body")
    body = bodies[0]
    guards, tail = leading_if_returns(body, context)
    cs.require(len(guards) > 0,
               f"{context}: queued UI body must first reject stale clients")
    cs.require(all(returned == "return;" for _, returned, _ in guards),
               f"{context}: stale-client guard must return before UI writes")

    names = callback_generation_conditions([condition for condition, _, _ in guards])
    cs.require(len(names) == 1,
               f"{context}: guarded generation must come from one rendering generation variable")
    generation = next(iter(names))
    require_callback_generation_declaration(code, generation, context)

    triggered = [False] * len(guards)
    for client_current in (False, True):
        for generation_current in (False, True):
            returned = False
            for index, (condition, _, _) in enumerate(guards):
                if evaluate_callback_condition(
                        condition, generation, client_current, generation_current, context):
                    triggered[index] = True
                    returned = True
                    break
            expected = not (client_current and generation_current)
            cs.require(returned == expected,
                       f"{context}: queued UI callback does not exactly reject stale clients")
    cs.require(all(triggered),
               f"{context}: queued UI callback contains an unreachable stale-client guard")

    cs.require(re.search(r"\bCommitPresent\s*\(", body) is None,
               f"{context}: queued UI callback must not commit Presented")
    for match in re.finditer(r"\bSetFirstFrame\s*\(", body):
        opening = body.find("(", match.start())
        closing = cs.matching_delimiter(body, opening, "(", ")")
        if closing < 0:
            raise AssertionError(f"{context}: unbalanced SetFirstFrame call")
        arguments = body[opening + 1:closing]
        cs.require("SurfaceFirstFrameState.Presented" not in compact_expr(arguments),
                   f"{context}: queued UI callback must not set first frame to Presented")
    cs.require(re.search(
        r"\bFirstFrameState\s*=\s*SurfaceFirstFrameState\s*\.\s*Presented\b", body
    ) is None,
               f"{context}: queued UI callback must not assign Presented directly")
    cs.require(re.search(r"\breturn\b", tail) is None,
               f"{context}: UI layout writes must remain reachable after stale-client guards")
    tail_compact = "".join(tail.split())
    cs.require("_remoteWidth=" in tail_compact and "_remoteHeight=" in tail_compact,
               f"{context}: UI layout writes must remain after the stale-client guard")


def sequence_source_kind(expression):
    compact = compact_expr(expression)
    if compact in (
        "frameSequence.GetValueOrDefault()",
        "frameSequence.GetValueOrDefault(0)",
        "frameSequence.GetValueOrDefault(0L)",
        "frameSequence??0",
        "frameSequence??0L",
    ):
        return "default"
    if compact == "frameSequence.Value":
        return "value"
    return None


def sequence_origins(statements, guard_conditions, context):
    origins = {}

    def record(name, kind):
        if name in origins and origins[name] != kind:
            raise AssertionError(f"{context}: conflicting sequence value source for `{name}`")
        origins[name] = kind

    for condition in guard_conditions:
        compact = compact_expr(condition)
        for match in re.finditer(r"frameSequenceisnot\{\}([A-Za-z_]\w*)", compact):
            record(match.group(1), "pattern")
        for match in re.finditer(r"frameSequenceis\{\}([A-Za-z_]\w*)", compact):
            record(match.group(1), "pattern")
    for statement, _, _ in statements:
        match = re.match(
            r"^(?:var|long|long\?|System\.Int64)\s+([A-Za-z_]\w*)\s*=\s*(.+);$",
            statement,
            re.S,
        )
        if not match:
            continue
        kind = sequence_source_kind(match.group(2))
        if kind is not None:
            record(match.group(1), kind)
    return origins


def sequence_operand_kind(operand, origins, context):
    compact = compact_expr(operand)
    if compact in ("this.frameSequence",):
        compact = "frameSequence"
    kind = sequence_source_kind(compact)
    if kind is not None:
        return kind
    if compact == "frameSequence.Value":
        return "value"
    if compact == "frameSequence":
        return "nullable"
    if compact in origins:
        return origins[compact]
    raise AssertionError(f"{context}: unsupported frame-sequence expression {operand!r}")


def split_relation(text):
    pairs = {")": "(", "]": "[", "}": "{"}
    stack = []
    found = None
    index = 0
    while index < len(text):
        char = text[index]
        if char in "([{":
            stack.append(char)
        elif char in ")]}":
            if not stack or stack.pop() != pairs[char]:
                raise AssertionError(f"unbalanced C# relation: {text!r}")
        elif not stack and char in "<>":
            operator = char
            if index + 1 < len(text) and text[index + 1] == "=":
                operator += "="
            if found is not None:
                raise AssertionError(f"unsupported compound C# relation: {text!r}")
            found = (index, operator)
            index += len(operator) - 1
        index += 1
    if stack:
        raise AssertionError(f"unbalanced C# relation: {text!r}")
    if found is None:
        return None
    start, operator = found
    return text[:start], operator, text[start + len(operator):]


def positive_relation(operator, threshold):
    if (operator == ">" and threshold == 0) or (operator == ">=" and threshold == 1):
        return True
    if (operator == "<=" and threshold == 0) or (operator == "<" and threshold == 1):
        return False
    raise AssertionError(
        f"unsupported frame-sequence threshold comparison `{operator} {threshold}`"
    )


def comparison_sequence_value(kind, positive_comparison, negated, has_value, positive, context):
    if kind == "value":
        return has_value and (positive if positive_comparison != negated else not positive)
    if kind == "default":
        matched = positive if positive_comparison else not positive
        return not matched if negated else matched
    if kind in ("nullable", "pattern"):
        matched = positive if positive_comparison else (has_value and not positive)
        if not negated:
            return matched
        if kind == "pattern":
            return not matched
        return not matched
    raise AssertionError(f"unsupported frame-sequence value kind {kind!r} in {context}")


def sequence_atom_value(atom, origins, has_value, positive, context):
    kind = None
    if atom == "frameSequence.HasValue":
        return has_value
    if atom == "frameSequenceisnull":
        return not has_value
    if atom == "frameSequenceisnotnull":
        return has_value

    pattern = re.fullmatch(r"frameSequenceis(not)?\{\}([A-Za-z_]\w*)", atom)
    if pattern:
        return has_value if pattern.group(1) is None else not has_value

    pattern = re.fullmatch(r"(.+?)is(not)?(<=|>=|<|>)(-?\d+)[lL]?", atom)
    if pattern:
        operand = pattern.group(1)
        negated = pattern.group(2) is not None
        operator = pattern.group(3)
        threshold = int(pattern.group(4))
        kind = sequence_operand_kind(operand, origins, context)
        positive_comparison = positive_relation(operator, threshold)
        return comparison_sequence_value(
            kind, positive_comparison, negated, has_value, positive, context
        )

    relation = split_relation(atom)
    if relation is not None:
        left, operator, right = relation
        left_value = re.fullmatch(r"(-?\d+)[lL]?", left)
        right_value = re.fullmatch(r"(-?\d+)[lL]?", right)
        if left_value and not right_value:
            operand = right
            threshold = int(left_value.group(1))
            operator = {"<": ">", "<=": ">=", ">": "<", ">=": "<="}[operator]
        elif right_value:
            operand = left
            threshold = int(right_value.group(1))
        else:
            raise AssertionError(f"{context}: unsupported frame-sequence comparison {atom!r}")
        kind = sequence_operand_kind(operand, origins, context)
        positive_comparison = positive_relation(operator, threshold)
        return comparison_sequence_value(
            kind, positive_comparison, False, has_value, positive, context
        )

    raise AssertionError(f"{context}: unsupported frame-sequence predicate {atom!r}")


def evaluate_commit_condition(
        condition, mount_current, active, has_value, positive, origins, context):
    formula = parse_boolean_formula(condition, context)

    def leaf(atom):
        compact, negate = unwrap_boolean_suffix(atom)
        if compact == "true":
            value = True
        elif compact == "false":
            value = False
        elif compact == "MatchesLocked(token)":
            value = mount_current
        elif compact == "_active":
            value = active
        else:
            value = sequence_atom_value(
                compact, origins, has_value, positive, context
            )
        return not value if negate else value

    return evaluate_boolean_formula(formula, leaf, context)


def mode_atom_value(atom, unchanged, context):
    compact, negate = unwrap_boolean_suffix(atom)
    equal_forms = {
        "_state.PresentationMode==mode",
        "mode==_state.PresentationMode",
        "_state.PresentationMode.Equals(mode)",
        "mode.Equals(_state.PresentationMode)",
    }
    unequal_forms = {
        "_state.PresentationMode!=mode",
        "mode!=_state.PresentationMode",
    }
    if compact in equal_forms:
        value = unchanged
    elif compact in unequal_forms:
        value = not unchanged
    else:
        raise AssertionError(
            f"{context}: unsupported presentation-mode predicate {atom!r}"
        )
    return not value if negate else value


def evaluate_switch_condition(condition, mount_current, active, unchanged, context):
    formula = parse_boolean_formula(condition, context)

    def leaf(atom):
        compact, negate = unwrap_boolean_suffix(atom)
        if compact == "true":
            value = True
        elif compact == "false":
            value = False
        elif compact == "MatchesLocked(token)":
            value = mount_current
        elif compact == "_active":
            value = active
        else:
            value = mode_atom_value(compact, unchanged, context)
        return not value if negate else value

    return evaluate_boolean_formula(formula, leaf, context)


def commit_present_guard(texts=None):
    context = "Services/SurfaceCoordinator.cs / CommitPresent"
    code = masked_method(COORDINATOR, "CommitPresent", texts)
    lock_start, lock_end = locked_region(code)
    body = code[lock_start:lock_end]
    statements = top_level_statements(body)
    assignments = state_assignments(body)
    cs.require(len(assignments) == 1,
               f"{context}: expected one state update")
    match, _, closing, fields = assignments[0]
    expected = {
        "FirstFrameState": "SurfaceFirstFrameState.Presented",
        "LastFrameSequence": "sequence",
        "LastPresentAt": "timestamp",
    }
    for name, value in expected.items():
        if name == "LastFrameSequence":
            continue
        cs.require(fields.get(name) == value, f"{context}: {name} must be {value}")

    owner = None
    owner_index = -1
    for index, (statement, start, end) in enumerate(statements):
        if start <= match.start() < end:
            owner = statement
            owner_index = index
            break
    cs.require(owner is not None and re.match(r"^_state\s*=", owner) is not None,
               f"{context}: state update must be unconditional")
    tail = statements[owner_index + 1:]
    cs.require(
        len(tail) == 1 and return_statement_value(tail[0][0], context) == "returntrue;",
        f"{context}: successful presentation commit must end with return true",
    )

    guard_conditions = []
    for statement, _, _ in statements[:owner_index]:
        parts = parse_if(statement)
        if parts is None:
            continue
        returned = return_statement_value(parts[1], context)
        cs.require(returned == "returnfalse;",
                   f"{context}: every early return must reject an invalid commit with return false")
        guard_conditions.append(parts[0])
    origins = sequence_origins(statements, guard_conditions, context)

    for statement, _, _ in statements[:owner_index]:
        if parse_if(statement) is not None:
            continue
        compact = compact_expr(statement)
        if compact in ("varprevious=_state;", "vartimestamp=presentedAt??_now();"):
            continue
        declaration = re.match(
            r"^(?:var|long|long\?|System\.Int64)\s+([A-Za-z_]\w*)\s*=\s*(.+);$",
            statement,
            re.S,
        )
        cs.require(declaration is not None,
                   f"{context}: unexpected statement before the presentation commit")
        name = declaration.group(1)
        source = sequence_source_kind(declaration.group(2))
        cs.require(source is not None and origins.get(name) == source,
                   f"{context}: local `{name}` must derive directly from frameSequence")

    cs.require(len(guard_conditions) > 0, f"{context}: missing commit guards")
    triggered = [False] * len(guard_conditions)
    for mount_current in (False, True):
        for active in (False, True):
            for has_value, positive in ((False, False), (True, False), (True, True)):
                returned = False
                for index, condition in enumerate(guard_conditions):
                    rejected = evaluate_commit_condition(
                        condition, mount_current, active, has_value, positive,
                        origins, context,
                    )
                    cs.require(rejected is not None,
                               f"{context}: guard evaluates nullable Value without HasValue")
                    if rejected:
                        triggered[index] = True
                        returned = True
                        break
                valid = mount_current and active and has_value and positive
                cs.require(returned != valid,
                           f"{context}: guards must reject all invalid commits and allow exactly "
                           "the current mount with a positive frame sequence")
    cs.require(all(triggered), f"{context}: contains an unreachable early-failure guard")

    cs.require("LastFrameSequence" in fields,
               f"{context}: LastFrameSequence must carry the guarded positive sequence")
    sequence_value = compact_expr(fields["LastFrameSequence"])
    sequence_operand_kind(sequence_value, origins, context)

    update_start = lock_start + match.start()
    update_end = lock_start + closing + 1
    outside_update = code[:update_start] + code[update_end:]
    cs.require(not re.search(r"\bFirstFrameState\b", outside_update),
               f"{context}: must not reject currently Unavailable state; a real commit must "
               "recover to Presented")


def switch_presentation_guard(texts=None):
    context = "Services/SurfaceCoordinator.cs / SwitchPresentation"
    code = masked_method(COORDINATOR, "SwitchPresentation", texts)
    lock_start, lock_end = locked_region(code)
    body = code[lock_start:lock_end]
    statements = top_level_statements(body)
    assignments = state_assignments(body)
    cs.require(len(assignments) == 1,
               f"{context}: expected one state reset")
    match, _, closing, fields = assignments[0]
    expected = {
        "PresentationMode": "mode",
        "FirstFrameState": "SurfaceFirstFrameState.Waiting",
        "LastFrameSequence": "null",
        "LastPresentAt": "null",
        "StallState": "SurfaceStallState.Unknown",
    }
    for name, value in expected.items():
        cs.require(fields.get(name) == value, f"{context}: {name} must reset to {value}")

    owner = None
    owner_index = -1
    for index, (statement, start, end) in enumerate(statements):
        if start <= match.start() < end:
            owner = statement
            owner_index = index
            break
    cs.require(owner is not None,
               f"{context}: reset statement not found")

    guards = []
    for statement, _, _ in statements[:owner_index]:
        parts = parse_if(statement)
        cs.require(parts is not None,
                   f"{context}: no unconditional early return may bypass the mode-change reset")
        returned = return_statement_value(parts[1], context)
        cs.require(returned in ("returnfalse;", "returntrue;"),
                   f"{context}: early return guard must return a literal boolean")
        guards.append((parts[0], returned))
    cs.require(len(guards) > 0,
               f"{context}: missing current-mount and same-mode guards")

    own_if = parse_if(owner)
    if own_if is not None:
        condition, reset_body = own_if
        for unchanged in (False, True):
            changes_mode = evaluate_switch_condition(
                condition, True, True, unchanged, context
            )
            cs.require(changes_mode == (not unchanged),
                       f"{context}: reset must run only for a changed presentation mode")
        assignment_text = body[match.start():closing + 1]
        cs.require(
            compact_expr(strip_block_body(reset_body)).rstrip(";")
            == compact_expr(assignment_text).rstrip(";"),
            f"{context}: mode-change branch must contain only the state reset",
        )
        reset_after = owner_index + 1
        unconditional_reset = False
    else:
        cs.require(re.match(r"^_state\s*=", owner) is not None,
                   f"{context}: reset statement must update state")
        reset_after = owner_index + 1
        unconditional_reset = True

    tail = statements[reset_after:]
    cs.require(
        len(tail) == 1 and return_statement_value(tail[0][0], context) == "returntrue;",
        f"{context}: successful presentation switch must end with return true",
    )

    triggered = [False] * len(guards)
    for mount_current in (False, True):
        for active in (False, True):
            for unchanged in (False, True):
                result = None
                for index, (condition, returned) in enumerate(guards):
                    if evaluate_switch_condition(
                            condition, mount_current, active, unchanged, context):
                        triggered[index] = True
                        result = returned
                        break
                if not (mount_current and active):
                    cs.require(result == "returnfalse;",
                               f"{context}: stale mounts must return false before same-mode checks")
                elif not unchanged:
                    cs.require(result is None,
                               f"{context}: a changed mode must reach the reset path")
                elif unconditional_reset:
                    cs.require(result == "returntrue;",
                               f"{context}: same presentation mode must return true without reset")
                else:
                    cs.require(result in (None, "returntrue;"),
                               f"{context}: same presentation mode must not reset")
    cs.require(all(triggered),
               f"{context}: contains an unreachable early-return guard")


def mark_frame_unavailable_bound_guard(texts=None):
    context = "Views/RdpView.xaml.cs / MarkFrameUnavailable"
    raw = texts.get(VIEW, source(VIEW)) if texts else source(VIEW)
    constant = re.search(r"\bconst\s+int\s+PendingFirstFrameMaxTries\s*=\s*(\d+)\s*;",
                         cs.mask_csharp(raw))
    cs.require(constant is not None and int(constant.group(1)) == 600,
               "Views/RdpView.xaml.cs: PendingFirstFrameMaxTries must remain 600")
    code = masked_method(VIEW, "MarkFrameUnavailable", texts)
    guards = []
    consumed = 0
    for statement, _, end in top_level_statements(code):
        parts = parse_if(statement)
        if parts is None:
            break
        returned = return_statement_value(parts[1], context)
        if returned != "return;":
            break
        guards.append((parts[0], end))
        consumed = end
    cs.require(len(guards) > 0,
               f"{context}: retry guard must return before marking the first frame unavailable")
    tail_code = code[consumed:]
    cs.require(re.search(r"\breturn\b", tail_code) is None,
               f"{context}: failure path must remain reachable after the retry guard")
    tail_statements = top_level_statements(tail_code)
    cs.require(
        len(tail_statements) > 0
        and compact_expr(tail_statements[0][0]) == "_pendingFirstFrame=false;",
        f"{context}: retry guard fallthrough must start by clearing _pendingFirstFrame",
    )
    cs.require_in_order(
        compact_expr(tail_code),
        "_pendingFirstFrame=false;",
        "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount);",
        "FailureLog.Write(",
        "ShowOverlay(",
        where=context,
    )

    token_pattern = re.compile(
        r"\s*(\+\+|--|<=|>=|==|!=|&&|\|\||[!()+\-*/<>]|\d+|[A-Za-z_]\w*)")

    def parse_retry_condition(condition):
        tokens = []
        index = 0
        while index < len(condition):
            match = token_pattern.match(condition, index)
            if match is None:
                if not condition[index:].strip():
                    break
                raise AssertionError(
                    f"{context}: unsupported retry condition near {condition[index:index + 24]!r}")
            tokens.append(match.group(1))
            index = match.end()
        position = 0

        def peek():
            return tokens[position] if position < len(tokens) else None

        def take(expected=None):
            nonlocal position
            token = peek()
            if token is None or (expected is not None and token != expected):
                raise AssertionError(f"{context}: malformed retry condition")
            position += 1
            return token

        def parse_or():
            node = parse_and()
            while peek() == "||":
                take("||")
                node = ("or", node, parse_and())
            return node

        def parse_and():
            node = parse_comparison()
            while peek() == "&&":
                take("&&")
                node = ("and", node, parse_comparison())
            return node

        def parse_comparison():
            node = parse_additive()
            if peek() in ("==", "!=", "<", "<=", ">", ">="):
                operator = take()
                node = ("cmp", operator, node, parse_additive())
            return node

        def parse_additive():
            node = parse_multiplicative()
            while peek() in ("+", "-"):
                operator = take()
                node = ("arith", operator, node, parse_multiplicative())
            return node

        def parse_multiplicative():
            node = parse_unary()
            while peek() in ("*", "/"):
                operator = take()
                node = ("arith", operator, node, parse_unary())
            return node

        def parse_unary():
            token = peek()
            if token == "!":
                take("!")
                return ("not", parse_unary())
            if token in ("++", "--"):
                take()
                kind = "preinc" if token == "++" else "predec"
                return kind, parse_unary()
            if token == "-":
                take("-")
                return "neg", parse_unary()
            if token == "+":
                take("+")
                return parse_unary()
            return parse_postfix()

        def parse_postfix():
            node = parse_primary()
            while peek() in ("++", "--"):
                token = take()
                kind = "postinc" if token == "++" else "postdec"
                node = (kind, node)
            return node

        def parse_primary():
            token = take()
            if token.isdigit():
                return "const", int(token)
            if token in ("true", "false"):
                return "const", token == "true"
            if re.fullmatch(r"[A-Za-z_]\w*", token):
                return "var", token
            if token == "(":
                node = parse_or()
                take(")")
                return node
            raise AssertionError(f"{context}: unsupported retry token {token!r}")

        expression = parse_or()
        cs.require(position == len(tokens), f"{context}: unexpected retry condition tail")
        return expression, [int(token) for token in tokens if token.isdigit()]

    parsed_guards = []
    literal_values = set()
    for condition, _ in guards:
        expression, literals = parse_retry_condition(condition)
        parsed_guards.append(expression)
        literal_values.update(literals)

    def evaluate(node, env):
        kind = node[0]
        if kind == "const":
            return node[1]
        if kind == "var":
            name = node[1]
            cs.require(name in env, f"{context}: unknown retry identifier {name}")
            return env[name]
        if kind == "not":
            value = evaluate(node[1], env)
            cs.require(type(value) is bool, "retry negation must apply to a boolean")
            return not value
        if kind in ("preinc", "predec", "postinc", "postdec"):
            target = node[1]
            cs.require(target[0] == "var" and target[1] == "_pendingFirstFrameTries",
                       "retry counter increment must target _pendingFirstFrameTries")
            old = env[target[1]]
            delta = 1 if kind.endswith("inc") else -1
            env[target[1]] = old + delta
            return env[target[1]] if kind.startswith("pre") else old
        if kind == "neg":
            value = evaluate(node[1], env)
            cs.require(type(value) is int, "retry negation must apply to an integer")
            return -value
        if kind == "arith":
            left = evaluate(node[2], env)
            right = evaluate(node[3], env)
            cs.require(type(left) is int and type(right) is int,
                       "retry arithmetic must use integers")
            operator = node[1]
            if operator == "+":
                return left + right
            if operator == "-":
                return left - right
            if operator == "*":
                return left * right
            cs.require(right != 0, "retry arithmetic division by zero")
            return left // right
        if kind == "cmp":
            left = evaluate(node[2], env)
            right = evaluate(node[3], env)
            operator = node[1]
            if operator in ("==", "!="):
                return left == right if operator == "==" else left != right
            cs.require(type(left) is int and type(right) is int,
                       "retry ordering comparison must use integers")
            return {
                "<": left < right,
                "<=": left <= right,
                ">": left > right,
                ">=": left >= right,
            }[operator]
        if kind in ("and", "or"):
            left = evaluate(node[1], env)
            cs.require(type(left) is bool, "retry boolean operator requires booleans")
            if kind == "and" and not left:
                return False
            if kind == "or" and left:
                return True
            right = evaluate(node[2], env)
            cs.require(type(right) is bool, "retry boolean operator requires booleans")
            return right
        raise AssertionError(f"unsupported retry AST node: {kind}")

    probe_tries = set(range(-2, 606))
    for value in literal_values:
        probe_tries.update((value - 2, value - 1, value, value + 1, value + 2))
    triggered = [False] * len(parsed_guards)
    for pending, tries in [(False, 0), (False, 600), (False, 1_000_000)] + [
            (True, value) for value in sorted(probe_tries)]:
        env = {
            "_pendingFirstFrame": pending,
            "_pendingFirstFrameTries": tries,
            "PendingFirstFrameMaxTries": 600,
        }
        returned = False
        for index, expression in enumerate(parsed_guards):
            result = evaluate(expression, env)
            cs.require(type(result) is bool, "retry guard condition must be boolean")
            if result:
                triggered[index] = True
                returned = True
                break
        if not pending:
            cs.require(returned,
                       "MarkFrameUnavailable must return immediately when no first frame is pending")
        else:
            expected_return = tries < 600
            cs.require(returned == expected_return,
                       f"MarkFrameUnavailable has incorrect retry/failure boundary at {tries}")
            cs.require(env["_pendingFirstFrameTries"] == tries + 1,
                       "MarkFrameUnavailable must increment the retry counter exactly once")
    cs.require(all(triggered),
               "MarkFrameUnavailable contains an unreachable retry guard")


def changed_source(file, edits):
    original = source(file)
    updated = original
    for old, new in edits:
        cs.require(updated.count(old) == 1,
                   f"{file}: mutation pattern must be unique: {old[:80]!r}")
        updated = updated.replace(old, new)
    cs.require(updated != original, f"{file}: mutation did not change source")
    return updated


def changed_method_source(file, method, old, new):
    original = source(file)
    body = cs.method_body(original, method)
    cs.require(body.count(old) == 1,
               f"{file} / {method}: method mutation must be unique: {old[:80]!r}")
    cs.require(original.count(body) == 1,
               f"{file} / {method}: method body must be unique in its source file")
    updated = original.replace(body, body.replace(old, new, 1), 1)
    cs.require(updated != original, f"{file} / {method}: mutation did not change source")
    return updated


class SurfaceLifecycleChecks(unittest.TestCase):
    def test_page_reentry_and_navigation_cleanup(self):
        check(PAGE, "OnNavigatedTo", "ActivateSurfaces()")
        check(PAGE, "OnNavigatedFrom", "DeactivateSurfaces()")
        for event, handler in (("VM.SurfaceRefreshRequested", "OnSurfaceRefreshRequested"),
                               ("VM.EmbedClientChanged", "OnEmbedClientChanged"),
                               ("LayoutUpdated", "OnLayoutUpdatedForHosts"),
                               ("MstscaxHostTarget.SizeChanged", "OnHostSizeChanged")):
            with self.subTest(event=event):
                check(PAGE, "ActivateSurfaces", f"{event} -= {handler}", f"{event} += {handler}")
                check(PAGE, "DeactivateSurfaces", f"{event} -= {handler}")
        check(PAGE, "ActivateSurfaces", "_pageAlive = true", "LayoutSurfaces()", "_refreshTimer.Start()")
        check(PAGE, "OnEmbedClientChanged", "if (_pageAlive)", "LayoutSurfaces()", under="TryEnqueue(() =>")
        check(PAGE, "DeactivateSurfaces", "_pageAlive = false", "Increment(ref _freezeCacheGeneration)",
              "_refreshTimer?.Stop()", "cell.CaptureView.Detach()", "cell.SetClient(null)",
              absent=("DisposeSurface(", "CloseMstscaxChannel(", "Disconnect("))
        check("Views/RdpSurfaceCell.xaml.cs", "SetClient", "ReferenceEquals(_client, client)",
              "if (client is null)", "SurfaceView.DetachClient()", "else", "SurfaceView.AttachClient(client)")

    def test_switches_use_layout_preferences_and_detach_before_reassignment(self):
        check(PAGE, "PromoteToMain", "if (!VM.TrySaveRdpSurfaceMainChannel(channelId)) return;",
              "RelayoutWithFlip(")
        check(SWAP, "SwapSlots", "if (!VM.TrySwapRdpSurfaceSlots(CurrentLayoutMode, GridPageSize, _gridPage, visible, from, to)) return;",
              "RelayoutWithFlip(")
        check("ViewModels/MainViewModel.RdpPageUiBoundary.cs", "TrySaveRdpSurfaceMainChannel",
              "CommitRdpUiPreference(", "window.SurfaceMainChannel = channelId", "window.SurfaceMainChannel = previous")
        check("ViewModels/MainViewModel.RdpPageUiBoundary.cs", "TrySwapRdpSurfaceSlots",
              "CaptureRdpSurfaceOrder(layout).Exchange(", "if (swap is not { } result) return false;",
              "CommitRdpUiPreference(", "window.SurfaceSlotOrder = result.Order", "window.SurfaceMainChannel = result.NewMain",
              "window.SurfaceSlotOrder = formerOrder", "window.SurfaceMainChannel = formerMain")
        check(PAGE, "RelayoutWithFlip", "FreezeWithCache(", "LayoutSurfaces()", "PlayPromoteAnimation(")
        check(PAGE, "LayoutSurfaces", "if (!_pageAlive)", "!string.Equals(cell.ChannelId, id,",
              "cell.SetClient(null)", "cell.CaptureView.Attach(id)", "VM.GetSurfaceClient(id)")
        check(PAGE, "ProcessFreezeFramesAsync", "!CanPublishFreezeFrame(attempt, cell)", "return false",
              "VM.TryPublishSurfaceFreeze(cell.Capture, sharp, blurred)")

    def test_freeze_frames_are_owned_by_the_current_connection_and_window(self):
        cache_file = "Services/SurfaceFreezeCache.cs"
        cell_file = "Views/RdpSurfaceCell.xaml.cs"
        check(cache_file, "SameSource",
              "ReferenceEquals(left.Surface, right.Surface)",
              "left.ConnectionInstance == right.ConnectionInstance",
              "left.ControlHwnd == right.ControlHwnd")
        check(cache_file, "Begin", "current(channelId)", "PruneLocked(channelId, identity)",
              "identity is null ? null : new Capture(channelId, identity, ++_sequence)")
        check(cache_file, "Publish", "current(capture.ChannelId)", "PruneLocked(capture.ChannelId, identity)",
              "if (!SameSource(identity, capture.Source)) return false;",
              "previous.Captured.Sequence >= capture.Sequence) return false;",
              "_frames[capture.ChannelId] = new Frame(capture, sharp, blurred)")
        check(cache_file, "TryRead", "PruneLocked(channelId, current(channelId))",
              "_frames.TryGetValue(channelId, out frame!)")
        check(cache_file, "PruneLocked", "!SameSource(previous.Captured.Source, current)",
              "_frames.Remove(channelId)")
        check(VM, "CurrentFreezeIdentity", "!IsMstscaxMode", "GetConnectedSurfaceTarget(channelId)",
              "target.Connection is not IMstscaxSurface surface", "var hwnd = surface.ControlHwnd",
              "new(surface, target.ConnectStartedAt, hwnd)")
        check(VM, "DisposeMstscaxSurface", "_mstscaxTargets.TryRemove(channelId, out _)",
              "_surfaceFreezeCache.Forget(channelId)")
        check(VM, "TryCloseMstscaxChannel", "_mstscaxTargets.TryRemove(key, out _)", "_surfaceFreezeCache.Forget(key)")
        check(CHANNEL_PAGE, "RefreshFreezeCache", "var channelId = _channelId",
              "var pageGeneration = Volatile.Read(ref _pageGeneration)", "VM.BeginSurfaceFreezeCapture(channelId)",
              "var controlHwnd = capture.Source.ControlHwnd", "CaptureScreenSnapshot(rect, controlHwnd)",
              "await DecodeFreezeImageAsync(pair.Value.Blurred)", "pageGeneration != Volatile.Read(ref _pageGeneration)",
              "!string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase)",
              "MstscaxVisibilityGate.IsSuspended", "return;", "VM.TryPublishSurfaceFreeze(capture, sharp, blurred)")
        check(PAGE, "CollectCells", "VM.BeginSurfaceFreezeCapture(channelId)", "capture?.Source.ControlHwnd",
              "new FreezeCell(slot, cell, channelId, surface, controlHwnd, content, window, capture)")
        check(CHANNEL_PAGE, "FreezeWithCache", "VM.TryReadSurfaceFreeze(_channelId, out var frame)",
              "_displayedFreeze = frame", "ShowFreezeTransition(frame.Sharp, frame.Blurred)")
        check(PAGE, "FreezeWithCache", "VM.TryReadSurfaceFreeze(channelId, out var frame)",
              "cell.ShowBlurFreeze(frame)", "cell.ShowFreezeTransition(frame)",
              texts={PAGE: source(PAGE)[source(PAGE).index("private void FreezeWithCache(bool blurFreeze)"): ]})
        for file in (CHANNEL_PAGE, cell_file):
            check(file, "UpdateDialogBlur", "!VM.TryReadSurfaceFreeze(_channelId, out var frames)",
                  "_dialogBlurFade?.Stop()", "_dialogBlurSource = null")
        check(CHANNEL_PAGE, "RefreshSurface", "!VM.IsCurrentSurfaceFreeze(_channelId, frame)",
              "UnfreezeHosts()", "HideFreezeTransition()")
        check(cell_file, "ApplyMstscaxChrome", "!VM.IsCurrentSurfaceFreeze(_channelId, frame)", "HideFreezeFrame()")

    def test_view_detaches_consumers_without_disposing_the_borrowed_client(self):
        check(VIEW, "AttachClient", "DetachClient()", "HookClient(_client)", "AddFrameConsumer()",
              "MarkPendingFirstFrame()", "StartPresentTimer()")
        check(VIEW, "HookClient", "_frames.Bind(client,", "client.FrameArrived += OnFrameArrived",
              "client.FrameArrived -= OnFrameArrived")
        check(VIEW, "UnhookClient", "_frames.Release(client)")
        for event, handler in (("Connected", "OnClientConnected"), ("Disconnected", "OnClientDisconnected"),
                               ("DesktopResized", "OnDesktopResized")):
            with self.subTest(event=event):
                check(VIEW, "HookClient", f"client.{event} += {handler}")
                self.assertNotIn(f"oldClient.{event} -= {handler}", source(VIEW))
                check(VIEW, "UnhookClient", f"client.{event} -= {handler}")
        for method in ("DetachClient", "Disconnect"):
            self.assertEqual(method_compact(VIEW, method).count("UnhookClient(oldClient)"), 1)
        check(VIEW, "DetachClient", "StallPreview?.Invalidate(this)", "UnhookClient(oldClient)", "RemoveFrameConsumer()",
              "Increment(ref _renderGeneration)", "ReleaseAvc444Presenter(", "ReleaseRenderer(releasingMount, retired: true)",
              "RetireSoftRenderState()", "_presentTimer?.Stop()",
              absent=("oldClient.Dispose(", "_client.Dispose(", "Disconnect("))
        check(VIEW, "Disconnect", "UnhookClient(oldClient)", "oldClient.Dispose()")
        check(CLIENT, "AddFrameConsumer", "Increment(ref _frameConsumers)", "ApplyDecodePause()")
        check(CLIENT, "RemoveFrameConsumer", "Decrement(ref _frameConsumers)", "ApplyDecodePause()")

    def test_arrival_is_not_presentation_and_retired_software_frames_are_ignored(self):
        check(CLIENT, "OnNativeFrameReady", "Read(ref _frameSubscriptions)", "subscriber.Handler(this, args)")
        check(VIEW, "OnFrameArrived", "!ReferenceEquals(_client, client)", "Increment(ref _frameSeq)",
              "TryEnqueue(", "!IsCurrentClient(client, generation)", "EnsureRendererOnUi(",
              absent=("_presentedSeq =", "_pendingFirstFrame = false"))
        check(VIEW, "AwaitSoftRenderAsync", "await operation", "state.IsRetired", "generation !=",
              "Read(ref _renderGeneration)", "return;", "_presentedSeq = sequence", "_pendingFirstFrame = false")
        check(D3D, "TryPresentDirtyLocked", "_swapChain!.Present(", "if (presentResult.Failure)",
              "return RdpDirtyPresentResult.FatalFailure", "AckDirtyFrame(", "RdpDirtyAckOutcome.Ok",
              "return RdpDirtyPresentResult.Presented")
        check(VIEW, "OnPresentTick", "seq == _presentedSeq && !_pendingFirstFrame", "TryPresentDirty(")
        check(VIEW, "OnPresentTick", "_presentedSeq = seq", "_pendingFirstFrame = false",
              under="if (dirtyResult == RdpDirtyPresentResult.Presented)")
        check(VIEW, "OnPresentTick", "_pendingFirstFrame = false", "FramesRendered++",
              under="if (gpuPresented && gpuOutcome == DirectTickOutcome.NewDirectFrame)")
        check("Services/DirectGpuBridge.cs", "Tick", "TryPresentDirect(", "TryTriggerStaleWgcReset(",
              "DirectTickOutcome.KeepLastFrame", "presented = true", "return DirectTickOutcome.NewDirectFrame")

    def test_d3d_renderer_has_explicit_retirement_evidence(self):
        check(VIEW, "EnsureRendererOnUi", "BeginTrackedGpuAllocation(_surfaceMount)",
              "new RdpD3DRenderer(", "_renderer.Initialize(", "SurfaceGpuResourceState.Ready")
        check(VIEW, "DetachClient", "var releasingMount = _mountLease.Retire(_surfaceMount)",
              "ReleaseRenderer(releasingMount, retired: true)")
        check(VIEW, "Disconnect", "var releasingMount = _mountLease.Retire(_surfaceMount)",
              "ReleaseRenderer(releasingMount, retired: true)")
        check(VIEW, "ReleaseRenderer", "SurfaceGpuResourceState.Releasing", "renderer.Dispose()",
              "released = renderer.ReleaseSucceeded", "CompleteLocalGpuRelease(token, retired, released)")
        check(VIEW, "CompleteLocalGpuRelease", "_gpuTeardownFailed |= !released",
              "if (_renderer is not null || _avc444Presenter != IntPtr.Zero) return;",
              "CompleteGpuRelease(token, !_gpuTeardownFailed)",
              "SurfaceGpuResourceState.ReleaseFailed : SurfaceGpuResourceState.Released")
        check(D3D, "Dispose", "if (_directSurfaceBound)", "UnbindDirectSurface()",
              "ReleaseSucceeded = false", "SetPanelSwapChain(IntPtr.Zero)", "ReleaseSucceeded = false",
              "ReleaseSharedTextureLocked()", "DisposeResource(_device,")
        check(D3D, "ReleaseSharedTextureLocked", "DisposeResource(_directPresentation,",
              "ReleaseSucceeded &= _directPresentation.ReleaseSucceeded", "CloseHandle(_sharedHandle)",
              "ReleaseSucceeded = false", absent=("_directSurfaceBound = false",))
        check(D3D, "DisposeResource", "resource.Dispose()", "catch", "ReleaseSucceeded = false")
        check(DIRECT, "Dispose", "slot.Texture?.Dispose()", "catch", "ReleaseSucceeded = false")
        check(DIRECT, "Close", "!CloseHandle(handle)", "ReleaseSucceeded = false")
        check(DIRECT, "Release", "Marshal.Release(ptr)", "catch", "ReleaseSucceeded = false")

    def test_native_avc_presenter_release_is_owned_and_combined_with_d3d(self):
        check(VIEW, "PresentAvc444", "var previousPresenter = _avc444Presenter",
              "client.PresentAvc444(ref _avc444Presenter", "_avc444Presenter != IntPtr.Zero",
              "_avc444Presenter != previousPresenter", "_renderer is null",
              "BeginTrackedGpuAllocation(_surfaceMount)", "if (result == 2)", "return true;")
        check(VIEW, "PresentAvc444", "ReleaseRenderer(_surfaceMount)",
              "_avc444PanelBindingAttempted = true", "SetPanelSwapChain(PartPanel, chain)",
              "_avc444SwapChain = chain", "SurfaceGpuResourceState.Ready", "catch",
              "client.DisableAvc444Direct()", "ReleaseAvc444Presenter()")
        check(VIEW, "ReleaseAvc444Presenter", "if (!retired && _renderer is null)",
              "SurfaceGpuResourceState.Releasing", "_avc444PanelBindingAttempted || _avc444SwapChain != IntPtr.Zero",
              "SetPanelSwapChain(PartPanel, IntPtr.Zero)", "released = false", "finally",
              "_avc444Presenter = IntPtr.Zero", "ycn_rdp_avc444_release_v1(presenter)",
              "released = false", "CompleteLocalGpuRelease(token, retired, released)")
        for method in ("DetachClient", "Disconnect"):
            check(VIEW, method, "var releasingMount = _mountLease.Retire(_surfaceMount)",
                  "ReleaseAvc444Presenter(", "releasingMount, retired: true)", "ReleaseRenderer(releasingMount, retired: true)")

    def test_missing_first_frame_and_hardware_failures_have_separate_paths(self):
        check(VIEW, "MarkFrameUnavailable", "PendingFirstFrameMaxTries", "_pendingFirstFrame = false",
              "FailureLog.Write(", "ShowOverlay(", absent=("Disconnect(", "_d3dFailed = true"))
        check(VIEW, "EnsureRendererOnUi", "new RdpD3DRenderer(", "_renderer.Initialize(", "else",
              "ReleaseRenderer(_surfaceMount)", "_d3dFailed = true", "ShowOverlay(")
        check(VIEW, "OnPresentTick", "ShowOverlay(", "return;", under="if (gpuOutcome == DirectTickOutcome.Fatal)")
        check(VIEW, "OnPresentTick", "MarkFrameUnavailable()", "return;",
              under="if (dirtyResult == RdpDirtyPresentResult.NoFrame)", absent=("_d3dFailed = true",))
        check(VIEW, "OnPresentTick", "if (_d3dFailed || _avc444Failed)", "return;", "ReleaseRenderer(_surfaceMount)",
              "_d3dFailed = true", "return;")
        check(VIEW, "PresentAvc444", "_avc444Failed = true", "ShowOverlay(", "return true;", under="if (wasDirect)")
        check(VIEW, "ReleaseAvc444Presenter", "SetPanelSwapChain(PartPanel, IntPtr.Zero)",
              "finally", "ycn_rdp_avc444_release_v1(")

    def test_capture_view_unsubscribes_and_cannot_unbind_another_panel(self):
        check(CAPTURE_VIEW, "MstscaxCaptureView", "VM.EmbeddedRdpFpsChanged += OnFpsSettingChanged",
              "if (_attached) Attach(_channelId)", under="Loaded += (_, _) =>")
        check(CAPTURE_VIEW, "MstscaxCaptureView", "VM.EmbeddedRdpFpsChanged -= OnFpsSettingChanged",
              "StopFpsTimer()", under="Unloaded += (_, _) =>")
        check(CAPTURE_VIEW, "Attach", "ReferenceEquals(_session.BoundPanel, CapturePanel)",
              "_session.Unbind(CapturePanel)", "GetOrCreateCaptureSession(", "session.Bind(CapturePanel)")
        check(CAPTURE_VIEW, "Attach", "_session.Faulted -= OnSessionFaulted", "_frames.Release(_session)",
              "_session.Unbind(CapturePanel)", "session.Faulted += OnSessionFaulted", "ReferenceEquals(_session, session)",
              "_frames.Bind(session,", "session.FramePresented += Presented", "session.FramePresented -= Presented",
              "session.Bind(CapturePanel)")
        check(CAPTURE_VIEW, "Detach", "ReleaseRemoteInput()", "_session.Faulted -= OnSessionFaulted",
              "_frames.Release(_session)", "_session.Unbind(CapturePanel)")
        check(CAPTURE_VIEW, "OnSessionFaulted", "TryEnqueue(", "!ReferenceEquals(_session, failedSession)",
              "!ReferenceEquals(failedSession.BoundPanel, CapturePanel)", "return;", "DisposeCaptureSession(")
        check(WGC, "Unbind", "!ReferenceEquals(_panel, panel)", "return;", "StopCapture()", "_panel = null")
        check(WGC, "RetargetWindow", "Unbind(panel)", "_sourceHwnd = sourceHwnd", "Bind(panel)")

    def test_capture_revision_and_first_present_order(self):
        check(WGC, "OnFrameArrived", "revision = _captureRevision", "TryGetNextFrame()",
              "revision == _captureRevision", "_pendingFrame = frame", "DisposeResource(replaced,",
              "PresentPending(sender, revision)", "DisposeResource(rejected,", absent=("Increment(ref _frames)",))
        check(WGC, "PostFault", "!IsCurrentSource(source, revision)", "return;", "Fault(stage, reason, error)",
              under="TryEnqueue(() =>")
        check(WGC, "PresentPending", "!ReferenceEquals(sender, _pool)", "revision != _captureRevision",
              "return;", "frame = _pendingFrame", "using var source = TryGetFrameTexture(",
              "_swapChain.Present(", "result.CheckError()", "if (firstForChain)",
              "SetPanelSwapChain(_swapChain.NativePointer)", "Increment(ref _frames)", "if (firstForChain)",
              "StopFirstFrameTimer()", "Notify(FramePresented,", "finally", "DisposeResource(frame,")
        check(WGC, "Resize", "_captureRevision++", "DisposeResource(pending,", "Recreate(", "_backBuffer?.Dispose()",
              "SetPanelSwapChain(IntPtr.Zero)", "_swapChain.Dispose()", "CreateSwapChain(", "ArmFirstFrameTimer()")

    def test_timeout_is_diagnostic_and_switching_provider_requires_confirmation(self):
        check(WGC, "OnFirstFrameTimeout", "!ReferenceEquals(sender, _firstFrameTimer)",
              "_firstFrameLate = true", "Record(acquired == 0", absent=("Fault(", "StopCapture(", "FallbackAsync("))
        check(WGC, "CreateDevice", "DriverType.Hardware", "if (rc.Failure", "DriverType.Warp")
        check(CAPTURE_VIEW, "Attach", "if (session.Bind(CapturePanel))", "_bindAttempts = 0", "else",
              "if (_bindAttempts == MaxBindAttempts && target is not null && session.LastFailedMount is { IsEmpty: false } failedMount)",
              "if (StillCurrent())",
              "OfferFreeRdpFallbackAsync(channelId, session, failedMount, target, StillCurrent)")
        check(VM, "OfferFreeRdpFallbackAsync", "!failedSession.IsForSurface(surface)", "!IsCurrentFailure()",
              "SurfaceFallbackState.Offered", "ShowMessageAsync(",
              "result != ContentDialogResult.Primary", "return;", "!IsCurrentFailure()",
              "return;", "TrySaveAnnouncedEdit(", "ClientMode = ClientModes.Embedded", "return;",
              "TryCloseMstscaxChannel(channelId, target)", "ConnectChannelSurfaceCore(channel, closeExistingMstscax: false)")

    def test_explicit_fallback_owns_failed_mount_target_and_accepted_decision(self):
        check(WGC, "Fault", "_lastFailedMount = _surfaceMount", "StopCapture()")
        check(WGC, "Bind", "_lastFailedMount = default", "_mountLease.Mount(null,")
        check(WGC, "MarkFallbackOutcome", "!failedMount.IsEmpty && failedMount == _lastFailedMount",
              "_surfaceState.SetRetiredFallback(failedMount, outcome)")
        check(COORDINATOR, "SetRetiredFallback", "if (_active || token.IsEmpty || token != _currentToken) return false;",
              "outcome == SurfaceFallbackState.Offered", "_state.FallbackState != SurfaceFallbackState.None",
              "_state.FallbackState != SurfaceFallbackState.Offered",
              "SurfaceFallbackState.Declined or SurfaceFallbackState.Unavailable or SurfaceFallbackState.Accepted",
              "_state = _state with { FallbackState = outcome }")
        check(CAPTURE_VIEW, "Attach", "var target = VM.GetConnectedSurfaceTarget(channelId)",
              "session.Bind(CapturePanel)", "session.LastFailedMount is { IsEmpty: false } failedMount", "var offer = new object()", "_fallbackOffer = offer",
              "ReferenceEquals(_fallbackOffer, offer) && _attached && IsLoaded",
              "string.Equals(_channelId, channelId, StringComparison.OrdinalIgnoreCase)",
              "_bindAttempts == MaxBindAttempts && !session.IsRunning",
              "MstscaxCaptureWindow.OwnsView(channelId, this)", "if (StillCurrent())",
              "OfferFreeRdpFallbackAsync(channelId, session, failedMount, target, StillCurrent)")
        check(CAPTURE_VIEW, "Detach", "_fallbackOffer = null", "_attached = false")
        check(CAPTURE_VIEW, "OnSessionFaulted", "var failedRevision = failedSession?.StallPreviewRevision",
              "failedSession.StallPreviewRevision != failedRevision", "return;", "VM.DisposeCaptureSession(")
        check(VM, "OfferFreeRdpFallbackAsync", "result != ContentDialogResult.Primary",
              "SurfaceFallbackState.Declined", "return;", "!IsCurrentFailure()",
              "!RdpSettings.Channels.Contains(channel)", "!MatchesConfiguredTarget(channel)", "return;",
              "TrySaveAnnouncedEdit(", "return;", "!TryCloseMstscaxChannel(channelId, target)",
              "return;", "SurfaceFallbackState.Accepted", "ConnectChannelSurfaceCore(channel, closeExistingMstscax: false)")
        # Require the full source-identity predicate used on both sides of the prompt.
        check(VM, "OfferFreeRdpFallbackAsync", "IsMstscaxCaptureMode && viewStillCurrent()",
              "GetConnectedSurfaceTarget(channelId) == target",
              "failedSession.IsCurrentFallbackFailure(failedMount, surface.CaptureHwnd)",
              "!_channelCapture.TryGetValue(channelId, out var current)",
              "ReferenceEquals(current, failedSession) && !current.IsRunning",
              "RdpTargets.Normalize(configured.Host), target.Host", "configured.User.Trim(), target.User")
        check(VM, "TryCloseMstscaxChannel", "lock (GetChannelMstscaxLock(key))",
              "current != expected", "ReferenceEquals(currentSurface, expected.Connection)",
              "return false;", "_channelMstscax.TryRemove(key, out surface)",
              "_channelCapture.TryGetValue(key, out var capture)", "capture.IsForSurface(surface)", "captured = capture;",
              "if (captured is not null) DisposeCaptureSession(key, captured)",
              absent=("DisposeCaptureSession(key);",))
        check(VM, "TryCloseMstscaxChannel", "_channelCapture.TryGetValue(key, out var capture)",
              "capture.IsForSurface(surface)", "captured = capture;",
              under="lock (GetChannelMstscaxLock(key))")
        self.assertIn("!failedMount.IsEmpty && failedMount == _lastFailedMount && _lastFault is not null && !IsRunning",
                      source(WGC))
        check(VM, "ConnectChannelSurfaceCore", "if (!closeExistingMstscax)", "return;",
              "CloseMstscaxChannel(channelId)")

    def test_wgc_stop_retires_callbacks_before_releasing_pool_and_swap_chain(self):
        check(WGC, "Bind", "_item.Closed += OnItemClosed", "Direct3D11CaptureFramePool.Create(",
              "pool.FrameArrived += OnFrameArrived", "pool.CreateCaptureSession(", "StartCapture()", "ArmFirstFrameTimer()")
        check(WGC, "ArmFirstFrameTimer", "timer.Tick += OnFirstFrameTimeout")
        check(WGC, "StopFirstFrameTimer", "timer.Stop()", "timer.Tick -= OnFirstFrameTimeout")
        check(WGC, "Fault", "StopCapture()", "Notify(Faulted,")
        check(WGC, "Dispose", "StopCapture()", "Faulted = null", "FramePresented = null")
        check(WGC, "StopCapture", "StopFirstFrameTimer()", "_captureRevision++", "pool.FrameArrived -= OnFrameArrived",
              "DisposeResource(pending,", "DisposeResource(session,", "DisposeResource(pool,")
        check(WGC, "StopCapture", "item.Closed -= OnItemClosed", "DisposeResource(pool,")
        check(WGC, "CreateDevice", "_rtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(")
        check(WGC, "StopCapture", "DisposeResource(_rtDevice as IDisposable,", "DisposeResource(_device,")
        for file, start, stop in ((WGC, "CreateSwapChain", "StopCapture"), (D3D, "InitializeLocked", "Dispose")):
            with self.subTest(file=file):
                check(file, start, "_swapChain = factory.CreateSwapChainForComposition(", "_backBuffer = _swapChain.GetBuffer<")
                check(file, stop, "SetPanelSwapChain(IntPtr.Zero)", "DisposeResource(_backBuffer,",
                      "DisposeResource(_swapChain,", "DisposeResource(_context,", "DisposeResource(_device,")
                check(file, "DisposeResource", ".Dispose()")

    def test_d3d_textures_and_direct_slots_have_release_paths(self):
        for name, field in (("CreateStaging", "_staging"), ("CreateFrameTexture", "_frameTexture")):
            check(D3D, name, f"{field} = _device!.CreateTexture2D(")
            check(D3D, "Dispose", f"DisposeResource({field},", "DisposeResource(_device,")
        check(D3D, "ResizeRemoteLocked", "_backBuffer?.Dispose()", "ReleaseSharedTextureLocked()",
              "ResizeBuffers(", "TryRecoverBackBuffer()", "_backBuffer = _swapChain?.GetBuffer<")
        check(D3D, "TryCreateDirectPresentation", "_directPresentation = new DirectGpuPresentation(")
        check(D3D, "Dispose", "ReleaseSharedTextureLocked()", "DisposeResource(_device,")
        check(D3D, "ReleaseSharedTextureLocked", "DisposeResource(_directPresentation,", "CloseHandle(_sharedHandle)")
        check(DIRECT, "DirectGpuPresentation", "slot.Texture = device.CreateTexture2D(", "slot.Handle =",
              "catch", "Dispose()", "throw;")
        check(DIRECT, "Dispose", "foreach (var slot in _slots)", "Release(slot.Buffer,", "Close(slot.Handle,",
              "slot.Texture?.Dispose()")

    def test_activex_connection_events_are_paired_and_content_is_probed_separately(self):
        check(ACTIVEX, "SampleFrame", "MstscaxFrameProbe.Capture(", "sample.HasContent", "TryRefreshParentWindow(")
        for event, sink in (("2", "_connectedDispatchSink"), ("DispIdLoginComplete", "_loginCompleteDispatchSink"),
                            ("DispIdDisconnected", "_disconnectedDispatchSink")):
            args = f"(_ocx, IidMsTscAxEvents, {event}, {sink})"
            check(ACTIVEX, "SubscribeConnectionEvents", "ComEventsHelper.Combine" + args)
            check(ACTIVEX, "Dispose", "ComEventsHelper.Remove" + args, "DestroyWindow(root)", "ReleaseComObject(_ocx)")

    def test_stall_samples_are_scoped_to_request_owner_and_presentation_revision(self):
        check(OBSERVATION, "RequestStallSample", "_frameConsumers", "DecodePaused", "RdpClientState.Connected",
              "return false;", "Request(owner, now)", absent=("AddFrameConsumer(", "FrameArrived +="))
        check(TAP, "Invalidate", "!ReferenceEquals(_view, view)", "return;", "Revision++", "CancelCore()")
        check(TAP, "CancelCore", "DropGpu()", "_owner = null", "_ready = null")
        check(TAP, "DeliverCpu", "ticket != _ticket", "sample.Revision != Revision", "!PreviewStallDetector.IsFresh(",
              "return;", "_ready = sample")
        check(TAP, "Take", "!ReferenceEquals(owner, _owner)", "return null;", "sample.Revision == Revision",
              "IsFresh(", "CancelCore()", "return valid ? sample : null")
        check("ViewModels/MainViewModel.PreviewStall.cs", "MarkStallPreviewUnavailable", "run.Interrupt()",
              "run.Available = false", absent=("ConfirmStallAsync(", "RequestTaskStallAsync("))

    def test_stall_observation_is_projected_but_task_policy_owns_stop(self):
        vm = "ViewModels/MainViewModel.PreviewStall.cs"
        detector = "Services/PreviewStallDetector.cs"
        check(detector, "Observe", "ObservedMs = next.SourceMs - baseline.SourceMs",
              "if (_alerted is not null || !IsStalled) return false;")
        check(detector, "Interrupt", "_baseline = null", "ObservedMs = 0", "StableTiles = 0")
        check(vm, "UpdateStallPreview", "run.Detector.Observe(sample)", "run.ReportObservation(",
              "run.Detector.IsStalled ? SurfaceStallState.Stalled : SurfaceStallState.Healthy",
              "if (alert)", "HandleStallAlert(", absent=("ConfirmStallAsync(", "RequestTaskStallAsync("))
        check(vm, "HandleStallAlert", "autoAuthorized && task.Auto && run.Attempt.Length > 0",
              "ConfirmStallAsync(", "return;", "NotificationService.Show(",
              absent=("RequestTaskStallAsync(",))
        check(vm, "ConfirmStallAsync", "!task.Auto || !run.Detector.IsStalled", "gateway.Server.CallMcpAsync(",
              "!task.Auto || !run.Detector.IsStalled", "SameStallRun(", "run.Epoch != epoch",
              "RequestTaskStallAsync(")
        check(vm, "ReportObservation", "mstsc.ReportPreviewStallState(Revision, state)",
              "embedded.ReportPreviewStallState(Revision, state)",
              absent=("ConfirmStallAsync(", "RequestTaskStallAsync("))
        check(vm, "Interrupt", "ReportObservation(SurfaceStallState.Unknown)", "Detector.Interrupt()")
        check(WGC, "ReportPreviewStallState", "revision == _captureRevision", "_surfaceState.SetStall(_surfaceMount, state)")
        check(TAP, "ReportState", "revision == Revision", "_view is IPreviewStallStateSink sink",
              "sink.SetPreviewStallState(this, state)")
        check(VIEW, "SetPreviewStallState", "ReferenceEquals(_client?.StallPreview, source)",
              "_surfaceCoordinator.SetStall(_surfaceMount, state)",
              texts={VIEW: source(VIEW).replace("void IPreviewStallStateSink.SetPreviewStallState",
                                               "private void SetPreviewStallState")})
        check(COORDINATOR, "CommitPresent", "StallState = previous.PresentationMode == mode ? previous.StallState : SurfaceStallState.Unknown")

    def test_direct_publisher_stop_keeps_owner_until_worker_join(self):
        rust = cs.read_text(cs.APP.parent.parent / "agent-rs/src/gpu_direct_capture.rs")
        desktop = cs.read_text(cs.APP.parent.parent / "agent-rs/src/desktop.rs")
        # Exact method boundaries keep unrelated fixture/log text from satisfying this guard.
        body = rust[rust.index("fn stop_publisher_in("):rust.index("pub fn publisher_status_json")]
        compact = "".join(body.split())
        cs.require_in_order(compact,
            "letSome(active)=guard.as_mut()else{returnOk(PublisherStopEvidence::NoPublisher)};",
            "active.start_request!=start_request",
            "returnOk(PublisherStopEvidence::DifferentPublisher);",
            "letSome(worker)=active.worker.take()else{",
            "active.stop.store(true,Ordering::Release);",
            "drop(guard);", "letjoined=worker.join();",
            "letmutguard=slot.lock()", "active.start_request==owner",
            "ifjoined.is_err(){", "active.stop_failed=true;",
            "returnErr(", "let_=guard.take();", "Ok(PublisherStopEvidence::WorkerJoined)",
            where="publisher stop/join must leave owner registered until successful join")
        self.assertEqual(compact.count("guard.take()"), 1)
        self.assertIn("return Err(if active.stop_failed", body)
        stop_start = rust.index("pub fn start_publisher(")
        start = "".join(rust[stop_start:rust.index("fn send_gpu_cmd", stop_start)].split())
        cs.require_in_order(start, 'stop_matching_publisher("",&log,Some(request_id))?;',
                            "publisher_slot().lock()", "ifpublisher.is_some()", where="publisher replacement")
        rpc = desktop[desktop.index('"gpu_direct_stop" =>'):desktop.index('"gpu_direct_status" =>')]
        self.assertIn("data: evidence.wire_value().to_string()", rpc)
        bridge = "Services/DirectGpuBridge.cs"
        check(bridge, "StopOwnedPublisher", "_publisherStopEvidence = new(pending.Generation, pending.StartRequest, PublisherStopStatus.Pending)",
              "!active.Server.IsCurrentGeneration(active.Generation)",
              "RecordPublisherStop(active.Generation, active.StartRequest, PublisherStopStatus.Unconfirmed)",
              "active.Server.CallMcpAsync(active.Generation, call,", "reply.DeliveryUncertain",
              "PublisherStopStatus.Rejected", "reply.Data switch", "PublisherStopStatus.WorkerJoined",
              "PublisherStopStatus.NoPublisher", "PublisherStopStatus.DifferentPublisher", "PublisherStopStatus.UnverifiedAck",
              "RecordPublisherStop(active.Generation, active.StartRequest, status)")
        check(bridge, "RecordPublisherStop", "Status: PublisherStopStatus.Pending",
              "pending.Generation != generation", "pending.StartRequest != startRequest", "return;",
              "_publisherStopEvidence = pending with { Status = status }")

    def test_surface_owners_do_not_directly_settle_tasks_notify_or_record_undo(self):
        forbidden = re.compile(r"\b(?:ReportSessionCompletion|TryComplete|TryFinalize|RunCoordinator|_runCoordinator|"
                               r"RequestTaskStallAsync|StopScope|RequestScopeStop|(?:VM|ViewModel)\s*\.\s*Stop|"
                               r"NotificationService|TaskEditHistory|RecordUndo|TaskMover)\b")
        for file in (CLIENT, OBSERVATION, TAP, D3D, ACTIVEX, WGC, VIEW, CAPTURE_VIEW, PAGE, SWAP,
                     "Services/DirectGpuBridge.cs", "Views/RdpSurfaceCell.xaml.cs",
                     STATE, COORDINATOR, LEASE, CHANNEL_PAGE):
            with self.subTest(file=file):
                violation = forbidden.search(cs.mask_csharp(source(file)))
                if violation:
                    self.fail(f"{file} directly references {violation.group()}")

    def test_surface_state_distinguishes_connection_window_and_mount(self):
        state = source(STATE)
        for field in ("ChannelId", "ConnectionInstance", "WindowTarget", "MountGeneration",
                      "PresentationMode", "CaptureState", "FirstFrameState", "LastFrameSequence",
                      "LastPresentAt", "StallState", "GpuResourceState", "FallbackState"):
            with self.subTest(field=field):
                self.assertIn(f"internal string {field}" if field == "ChannelId" else field, state)
        self.assertIn("internal long? LastFrameSequence", state)
        self.assertIn("internal long? LastPresentAt", state)
        self.assertIn("internal readonly record struct SurfaceMountToken(", state)
        self.assertIn("internal sealed record SurfaceState", state)
        self.assertIn("private static readonly Dictionary<ClientKey, ActiveMount> ActiveByClient",
                      source(COORDINATOR))
        self.assertIn("MountCore(null, channelId", source(COORDINATOR))
        check(COORDINATOR, "Mount", "MountCore(connectionOwner, channelId, connectionInstance")
        check(COORDINATOR, "MountCore",
              "var normalizedChannel = channelId.Trim().ToUpperInvariant();",
              "var key = new ClientKey(normalizedChannel, connectionInstance, connectionOwner);",
              "ActiveByClient.TryGetValue(key, out previous);",
              "var generation = Interlocked.Increment(ref s_nextMountGeneration);",
              "new SurfaceMountToken(channelId, connectionInstance, windowTarget, generation)",
              "_currentKey = key;", "_currentToken = token;", "_active = true",
              "LastFrameSequence = null", "LastPresentAt = null",
              "ActiveByClient[key] = new ActiveMount(this, token, superseded);",
              "previous.Coordinator.MarkSupersededLocked(previous.Token);",
              "callback(previous.Token);")
        check(COORDINATOR, "IsCurrent", "MatchesLocked(token)", "&& _active")
        check(COORDINATOR, "MatchesLocked",
              "if (token.IsEmpty || _mountGeneration != token.MountGeneration ||",
              "_currentToken != token || _currentKey is not { } key)",
              "return false;",
              "ActiveByClient.TryGetValue(key, out var active)",
              "active.Coordinator == this", "active.Token == token")
        check(COORDINATOR, "MarkSupersededLocked",
              "if (_currentToken != token) return;", "_active = false;", "_mountGeneration++;",
              "_state = ReleasedState(_state);")
        commit_present_guard()
        check(COORDINATOR, "Release", "if (!MatchesLocked(token) || !_active) return false;",
              "ActiveByClient.Remove(key);", "_active = false;", "_mountGeneration++;",
              "_state = ReleasedState(_state);")
        coordinator = compact_source(COORDINATOR)
        cs.require_in_order(
            coordinator,
            "ReleasedState(SurfaceStatestate)", "FirstFrameState=SurfaceFirstFrameState.Unknown",
            "LastFrameSequence=null", "LastPresentAt=null",
            where="Services/SurfaceCoordinator.cs / ReleasedState")

    def test_embedded_view_mounts_by_connection_and_commits_after_real_present(self):
        check(VIEW, "MountSurface", "_mountLease.Mount(", "client.ConnectionInstance",
              "SurfaceIdentity.ForWindow(PartPanel)", "superseded: OnSurfaceSuperseded")
        check(VIEW, "OnSurfaceSuperseded", "!_surfaceMount.Equals(token)", "return;",
              "DetachClient()")
        check(VIEW, "AttachClient", "DetachClient()", "_client = client", "MountSurface(_client)",
              "HookClient(_client)", "AddFrameConsumer()", "MarkPendingFirstFrame()", "StartPresentTimer()")
        check(VIEW, "DetachClient", "_mountLease.Retire(_surfaceMount)", "oldClient.StallPreview?.Invalidate(this)",
              "oldClient.RemoveFrameConsumer()", "Increment(ref _renderGeneration)",
              "ReleaseAvc444Presenter(", "ReleaseRenderer(releasingMount, retired: true)")
        check(VIEW, "Disconnect", "_mountLease.Retire(_surfaceMount)", "oldClient.StallPreview?.Invalidate(this)",
              "oldClient.Dispose()", "ReleaseAvc444Presenter(")
        check(VIEW, "OnFrameArrived", absent=("CommitPresent(",))
        check(VIEW, "OnPresentTick", "_presentedSeq = seq",
              "_pendingFirstFrame = false",
              "_surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.EmbeddedD3D, seq)",
              under="if (dirtyResult == RdpDirtyPresentResult.Presented)")
        check(VIEW, "OnPresentTick", "_pendingFirstFrame = false",
              "_surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.DirectGpu,",
              "gpuBridge.LastPresentedSequence", "FramesRendered++",
              under="if (gpuPresented && gpuOutcome == DirectTickOutcome.NewDirectFrame)")
        check(VIEW, "PresentAvc444", "_presentedSeq = seq", "_pendingFirstFrame = false",
              "_surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.Avc444Direct, seq)",
              "FramesRendered++")
        check(VIEW, "AwaitSoftRenderAsync", "await operation", "state.IsRetired", "generation !=",
              "Read(ref _renderGeneration)", "!_mountLease.IsCurrent(mount)", "return;",
              "_presentedSeq = sequence", "_pendingFirstFrame = false",
              "_surfaceCoordinator.CommitPresent(mount, SurfacePresentationMode.EmbeddedSoftware, sequence)")
        check(VIEW, "MarkFrameUnavailable", "_pendingFirstFrame = false",
              "_surfaceCoordinator.MarkFirstFrameUnavailable(_surfaceMount)", "FailureLog.Write(")

    def test_wgc_updates_last_present_only_after_takeover_and_every_success(self):
        check(WGC, "PresentPending", "_swapChain.Present(", "result.CheckError()", "if (firstForChain)",
              "SetPanelSwapChain(_swapChain.NativePointer)", "_swapChainAttached = true;",
              "var committed = !result.Failure;", "var sequence = Interlocked.Increment(ref _frames);",
              "if (committed)", "_surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, sequence)",
              "if (firstForChain)", "StopFirstFrameTimer()", "Notify(FramePresented,")
        check(WGC, "PresentPending", absent=("CommitPresent(",), under="if (firstForChain)")
        check(WGC, "StopCapture", "StopFirstFrameTimer()", "_captureRevision++", "_mountLease.Retire(releasingMount)",
              "pool.FrameArrived -= OnFrameArrived",
              "DisposeResource(pending,", "DisposeResource(session,", "DisposeResource(pool,")
        check(WGC, "Resize", "_captureRevision++", "_surfaceState.InvalidateFrameEvidence(_surfaceMount)",
              "DisposeResource(pending,", "_backBuffer?.Dispose()", "_swapChain.Dispose()")

    def test_wgc_allocation_and_teardown_report_actual_call_outcome_on_retired_token(self):
        check(WGC, "Bind", "_mountLease.Mount(null,", "_surfaceState.BeginTrackedGpuAllocation(_surfaceMount)",
              "CreateDevice(", "CreateSwapChain(", "_session.StartCapture()", "SurfaceGpuResourceState.Ready")
        check(WGC, "Resize", "InvalidateFrameEvidence(", "_surfaceState.BeginTrackedGpuAllocation(_surfaceMount)",
              "_backBuffer?.Dispose()", "_swapChain.Dispose()", "CreateSwapChain(", "if (ok)",
              "SurfaceGpuResourceState.Ready")
        check(WGC, "StopCapture", "var releasingMount = _surfaceMount", "SurfaceGpuResourceState.Releasing",
              "var released = DisposeResource(_stallProbe,", "_captureRevision++",
              "_mountLease.Retire(releasingMount)",
              "released &= DisposeResource(pending,", "released &= DisposeResource(session,",
              "released &= DisposeResource(pool,", "SetPanelSwapChain(IntPtr.Zero)",
              "released &= DisposeResource(_backBuffer,", "released &= DisposeResource(_swapChain,",
              "released &= DisposeResource(_rtDevice as IDisposable,", "released &= DisposeResource(_context,",
              "released &= DisposeResource(_device,", "_device = null;",
              "_mountLease.CompleteGpuRelease(releasingMount, released)")
        stop = method_compact(WGC, "StopCapture")
        self.assertEqual(stop.count("released=false;"), 3)  # two handlers and panel detach exceptions
        self.assertIn("released&=!_swapChainAttached||_panelPtr!=IntPtr.Zero;", stop)
        check(WGC, "DisposeResource", "value?.Dispose()", "return true;", "catch", "return false;")
        check(COORDINATOR, "CompleteGpuRelease", "lock (Gate)", "if (_active || !_requiresGpuReleaseEvidence || token.IsEmpty || token != _currentToken ||",
              "_state.GpuResourceState != SurfaceGpuResourceState.Releasing) return false;",
              "GpuResourceState = released ? SurfaceGpuResourceState.Released : SurfaceGpuResourceState.ReleaseFailed",
              absent=("ActiveByClient.Remove(", "SetCapture(", "CommitPresent("))

    def test_supersession_requires_evidence_on_old_wgc_mount_only(self):
        check(COORDINATOR, "MountCore", "_currentToken = token;", "_requiresGpuReleaseEvidence = false;",
              "_active = true;", "ActiveByClient[key] = new ActiveMount(this, token, superseded);",
              "previous.Coordinator.MarkSupersededLocked(previous.Token)")
        check(COORDINATOR, "BeginTrackedGpuAllocation", "if (!MatchesLocked(token) || !_active) return false;",
              "_requiresGpuReleaseEvidence = true;", "GpuResourceState = SurfaceGpuResourceState.Allocating")
        check(COORDINATOR, "MarkSupersededLocked", "if (_currentToken != token) return;",
              "_active = false;", "_state = ReleasedState(_state);")
        retired = compact_source(COORDINATOR)
        self.assertIn("GpuResourceState=state.GpuResourceStateisSurfaceGpuResourceState.ReadyorSurfaceGpuResourceState.Allocating"
                      "?(_requiresGpuReleaseEvidence?SurfaceGpuResourceState.Releasing:SurfaceGpuResourceState.Released)"
                      ":state.GpuResourceState,", retired)
        # A late completion only mutates its own inactive, still-retiring generation, once.
        check(COORDINATOR, "CompleteGpuRelease", "_active || !_requiresGpuReleaseEvidence || token.IsEmpty || token != _currentToken ||",
              "_state.GpuResourceState != SurfaceGpuResourceState.Releasing) return false;",
              "_state = _state with { GpuResourceState = released",
              "? SurfaceGpuResourceState.Released : SurfaceGpuResourceState.ReleaseFailed",
              absent=("ActiveByClient", "_currentToken =", "Mount(", "CaptureState =", "FirstFrameState ="))

    def test_first_frame_state_wiring_is_guarded(self):
        first_frame_state_guard()

    def test_timeout_rejects_any_stale_fact_and_accepts_equivalent_layouts(self):
        original = "if (_disposed || !ReferenceEquals(sender, _firstFrameTimer) || _swapChainAttached || _session is null) return;"
        for changed in (
                "if (_session is null || _swapChainAttached || !ReferenceEquals(_firstFrameTimer, sender) || _disposed) return;",
                "if (_disposed) return; if (_session is null) return; if (_swapChainAttached) return; "
                "if (!ReferenceEquals(sender, _firstFrameTimer)) return;"):
            first_frame_timeout_identity_guard({WGC: changed_source(WGC, [(original, changed)])})
        for changed in (original.replace("||", "&&"), original.replace("!ReferenceEquals", "ReferenceEquals"),
                        original.replace(" || _swapChainAttached", ""), original.replace("is null", "is not null")):
            with self.assertRaises(AssertionError):
                first_frame_timeout_identity_guard({WGC: changed_source(WGC, [(original, changed)])})

    def test_first_frame_state_guard_accepts_equivalent_layout(self):
        variants = [
            ("commit-present-reordered-conditions", COORDINATOR, [(
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;",
                "            if ((!_active) || (!MatchesLocked(token)))\n"
                "                return false;\n"
                "            if ((sequence <= 0) || (frameSequence is not { } sequence))\n"
                "                return false;",
            ), (
                "            _state = previous with\n"
                "            {\n"
                "                PresentationMode = mode,\n"
                "                CaptureState = SurfaceCaptureState.Active,\n"
                "                FirstFrameState = SurfaceFirstFrameState.Presented,\n"
                "                LastFrameSequence = sequence,\n"
                "                LastPresentAt = timestamp,\n"
                "                StallState = previous.PresentationMode == mode ? previous.StallState : SurfaceStallState.Unknown,\n"
                "                FallbackState = SurfaceFallbackState.None,\n"
                "            };",
                "            _state = previous with\n"
                "            {\n"
                "                LastPresentAt = timestamp,\n"
                "                LastFrameSequence = sequence,\n"
                "                FirstFrameState = SurfaceFirstFrameState.Presented,\n"
                "                PresentationMode = mode,\n"
                "                CaptureState = SurfaceCaptureState.Active,\n"
                "                StallState = previous.PresentationMode == mode ? previous.StallState : SurfaceStallState.Unknown,\n"
                "                FallbackState = SurfaceFallbackState.None,\n"
                "            };",
            )]),
            ("switch-presentation-reordered-and-reversed", COORDINATOR, [(
                "            if (_state.PresentationMode == mode) return true;\n"
                "            _state = _state with\n"
                "            {\n"
                "                PresentationMode = mode,\n"
                "                FirstFrameState = SurfaceFirstFrameState.Waiting,\n"
                "                LastFrameSequence = null,\n"
                "                LastPresentAt = null,\n"
                "                StallState = SurfaceStallState.Unknown,\n"
                "            };",
                "            if ((mode == _state.PresentationMode)) return true;\n"
                "            _state = _state with\n"
                "            {\n"
                "                StallState = (SurfaceStallState.Unknown),\n"
                "                LastPresentAt = (null),\n"
                "                LastFrameSequence = (null),\n"
                "                FirstFrameState = (SurfaceFirstFrameState.Waiting),\n"
                "                PresentationMode = mode,\n"
                "            };",
            )]),
            ("switch-presentation-positive-branch", COORDINATOR, [(
                "            if (_state.PresentationMode == mode) return true;\n"
                "            _state = _state with\n"
                "            {\n"
                "                PresentationMode = mode,\n"
                "                FirstFrameState = SurfaceFirstFrameState.Waiting,\n"
                "                LastFrameSequence = null,\n"
                "                LastPresentAt = null,\n"
                "                StallState = SurfaceStallState.Unknown,\n"
                "            };\n"
                "            return true;",
                "            if (mode != _state.PresentationMode)\n"
                "            {\n"
                "                _state = _state with\n"
                "                {\n"
                "                    PresentationMode = mode,\n"
                "                    FirstFrameState = SurfaceFirstFrameState.Waiting,\n"
                "                    LastFrameSequence = null,\n"
                "                    LastPresentAt = null,\n"
                "                    StallState = SurfaceStallState.Unknown,\n"
                "                };\n"
                "            }\n"
                "            return true;",
            )]),
            ("connected-queue-parenthesized-guard", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
                "                if (!(IsCurrentClient(client, generation))) return;\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
            )]),
            ("resized-queue-false-comparison", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _remoteWidth = e.Width;",
                "                if (IsCurrentClient(client, generation) is false) { return; }\n"
                "                _remoteWidth = e.Width;",
            )]),
            ("retry-bound-reversed-comparison", VIEW, [(
                "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)",
                "            if ((PendingFirstFrameMaxTries >= (++_pendingFirstFrameTries)) || "
                "_pendingFirstFrame == false)",
            )]),
            ("retry-bound-postfix-increment", VIEW, [(
                "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)",
                "            if (!_pendingFirstFrame || _pendingFirstFrameTries++ < PendingFirstFrameMaxTries)",
            )]),
            ("commit-present-combined-getvalue", COORDINATOR, [(
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (!MatchesLocked(token) || !_active || "
                "frameSequence.GetValueOrDefault() <= 0)\n"
                "                return false;\n"
                "            var previous = _state;",
            ), (
                "                LastFrameSequence = sequence,\n",
                "                LastFrameSequence = frameSequence.GetValueOrDefault(),\n",
            )]),
            ("commit-present-split-guards", COORDINATOR, [(
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (!(MatchesLocked(token) && _active)) return false;\n"
                "            if (!frameSequence.HasValue) return false;\n"
                "            var sequence = frameSequence.Value;\n"
                "            if (sequence <= 0) return false;\n"
                "            var previous = _state;",
            )]),
            ("commit-present-inverted-all-and-getvalue", COORDINATOR, [(
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (!(MatchesLocked(token) && _active && "
                "frameSequence.GetValueOrDefault() > 0)) return false;\n"
                "            var previous = _state;",
            ), (
                "                LastFrameSequence = sequence,\n",
                "                LastFrameSequence = frameSequence.GetValueOrDefault(),\n",
            )]),
            ("commit-present-default-sequence-split", COORDINATOR, [(
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            var sequence = frameSequence.GetValueOrDefault();\n"
                "            if (sequence <= 0) return false;\n"
                "            var previous = _state;",
            )]),
            ("switch-presentation-equals", COORDINATOR, [(
                "            if (_state.PresentationMode == mode) return true;\n",
                "            if (_state.PresentationMode.Equals(mode)) return true;\n",
            )]),
            ("switch-presentation-reversed-equals", COORDINATOR, [(
                "            if (_state.PresentationMode == mode) return true;\n",
                "            if (mode.Equals(_state.PresentationMode)) return true;\n",
            )]),
            ("connected-merged-identity-guard", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
                "                if (!ReferenceEquals(_client, client) || "
                "!IsCurrentClient(client, generation)) return;\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
            )]),
            ("resized-split-redundant-identity-guard", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _remoteWidth = e.Width;",
                "                if (!ReferenceEquals(_client, client)) return;\n"
                "                if (!IsCurrentClient(client, generation)) return;\n"
                "                _remoteWidth = e.Width;",
            )]),
            ("connected-direct-generation-comparison", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
                "                if (!ReferenceEquals(_client, client) || "
                "generation != System.Threading.Volatile.Read(ref _renderGeneration)) return;\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
            )]),
            ("retry-split-equivalent-guards", VIEW, [(
                "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)\n"
                "            {\n"
                "                return;\n"
                "            }",
                "            if (!_pendingFirstFrame) return;\n"
                "            if (++_pendingFirstFrameTries <= PendingFirstFrameMaxTries) return;",
            )]),
        ]
        for label, file, edits in variants:
            with self.subTest(variant=label):
                first_frame_state_guard({file: changed_source(file, edits)})

    def test_first_frame_state_guard_rejects_reviewed_mutations(self):
        switch_block = (
            "            _state = _state with\n"
            "            {\n"
            "                PresentationMode = mode,\n"
            "                FirstFrameState = SurfaceFirstFrameState.Waiting,\n"
            "                LastFrameSequence = null,\n"
            "                LastPresentAt = null,\n"
            "                StallState = SurfaceStallState.Unknown,\n"
            "            };"
        )
        mutations = [
            ("commit-present-rejects-unavailable", COORDINATOR, [(
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            if (_state.FirstFrameState == SurfaceFirstFrameState.Unavailable) return false;\n"
                "            var previous = _state;",
            )]),
            ("connected-queue-drops-current-client-guard", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
            )]),
            ("resized-queue-drops-current-client-guard", VIEW, [(
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _remoteWidth = e.Width;\n"
                "                _remoteHeight = e.Height;\n"
                "                client.StallPreview?.Invalidate(this);",
                "                _remoteWidth = e.Width;\n"
                "                _remoteHeight = e.Height;\n"
                "                client.StallPreview?.Invalidate(this);",
            )]),
            ("switch-presentation-clears-same-mode", COORDINATOR, [(
                "            if (_state.PresentationMode == mode) return true;\n"
                "            _state = _state with",
                "            _state = _state with",
            )]),
        ]
        for label, field_line in (
                ("switch-presentation-drops-first-frame-state", "                FirstFrameState = SurfaceFirstFrameState.Waiting,\n"),
                ("switch-presentation-drops-last-frame-sequence", "                LastFrameSequence = null,\n"),
                ("switch-presentation-drops-last-present-at", "                LastPresentAt = null,\n"),
                ("switch-presentation-drops-stall-state", "                StallState = SurfaceStallState.Unknown,\n")):
            mutations.append((label, COORDINATOR, [(
                switch_block, switch_block.replace(field_line, ""),
            )]))
        mutations.append(("retry-bound-uses-strict-less-than", VIEW, [(
            "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)",
            "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries < PendingFirstFrameMaxTries)",
        )]))
        for label, file, edits in mutations:
            with self.subTest(mutation=label):
                mutant = changed_source(file, edits)
                with self.assertRaises(AssertionError):
                    first_frame_state_guard({file: mutant})

    def test_first_frame_state_guard_rejects_actual_review_counterexamples(self):
        mutations = [
            (
                "connected-generation-constant-zero",
                VIEW,
                "OnClientConnected",
                "            var generation = System.Threading.Volatile.Read(ref _renderGeneration);",
                "            var generation = 0;",
            ),
            (
                "resized-generation-constant-zero",
                VIEW,
                "OnDesktopResized",
                "            var generation = System.Threading.Volatile.Read(ref _renderGeneration);",
                "            var generation = 0;",
            ),
            (
                "connected-ui-lambda-commits-presented",
                VIEW,
                "OnClientConnected",
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.CommitPresent(_surfaceMount, "
                "SurfacePresentationMode.EmbeddedD3D, e.Session);\n"
                "                _surfaceCoordinator.SetCapture(_surfaceMount, SurfaceCaptureState.Active);",
            ),
            (
                "resized-ui-lambda-commits-presented",
                VIEW,
                "OnDesktopResized",
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _remoteWidth = e.Width;",
                "                if (!IsCurrentClient(client, generation))\n"
                "                {\n"
                "                    return;\n"
                "                }\n\n"
                "                _surfaceCoordinator.CommitPresent(_surfaceMount, "
                "SurfacePresentationMode.EmbeddedD3D, e.Session);\n"
                "                _remoteWidth = e.Width;",
            ),
            (
                "retry-guard-followed-by-unconditional-return",
                VIEW,
                "MarkFrameUnavailable",
                "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)\n"
                "            {\n"
                "                return;\n"
                "            }",
                "            if (!_pendingFirstFrame || ++_pendingFirstFrameTries <= PendingFirstFrameMaxTries)\n"
                "            {\n"
                "                return;\n"
                "            }\n\n"
                "            return;",
            ),
            (
                "commit-present-arbitrary-early-failure",
                COORDINATOR,
                "CommitPresent",
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            if (presentedAt is null) return false;\n"
                "            var previous = _state;",
            ),
            (
                "commit-present-dead-early-failure",
                COORDINATOR,
                "CommitPresent",
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            var previous = _state;",
                "            if (frameSequence is not { } sequence || sequence <= 0) return false;\n"
                "            if (false) return false;\n"
                "            var previous = _state;",
            ),
            (
                "switch-presentation-wrong-early-return",
                COORDINATOR,
                "SwitchPresentation",
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (_state.PresentationMode == mode) return true;",
                "            if (!MatchesLocked(token) || !_active) return false;\n"
                "            if (mode == SurfacePresentationMode.DirectGpu) return false;\n"
                "            if (_state.PresentationMode == mode) return true;",
            ),
            (
                "commit-present-returns-false-after-update",
                COORDINATOR,
                "CommitPresent",
                "                FallbackState = SurfaceFallbackState.None,\n"
                "            };\n"
                "            return true;",
                "                FallbackState = SurfaceFallbackState.None,\n"
                "            };\n"
                "            return false;",
            ),
            (
                "switch-presentation-returns-false-after-reset",
                COORDINATOR,
                "SwitchPresentation",
                "                StallState = SurfaceStallState.Unknown,\n"
                "            };\n"
                "            return true;",
                "                StallState = SurfaceStallState.Unknown,\n"
                "            };\n"
                "            return false;",
            ),
        ]
        for label, file, method, old, new in mutations:
            with self.subTest(mutation=label):
                mutant = changed_method_source(file, method, old, new)
                with self.assertRaises(AssertionError):
                    first_frame_state_guard({file: mutant})

    def test_first_frame_state_reverse_variants_are_rejected(self):
        def changed(file, edits):
            original = source(file)
            updated = original
            for old, new in edits:
                self.assertEqual(updated.count(old), 1,
                                 f"{file}: mutation pattern must be unique: {old[:60]!r}")
                updated = updated.replace(old, new)
            self.assertNotEqual(original, updated)
            return updated

        mutations = [
            ("timeout-missing-unavailable", WGC, [(
                "        _firstFrameLate = true;\n"
                "        _surfaceState.MarkFirstFrameUnavailable(_surfaceMount);\n"
                "        Record(acquired == 0",
                "        _firstFrameLate = true;\n"
                "        Record(acquired == 0",
            )]),
            ("timeout-calls-fault", WGC, [(
                "        _firstFrameLate = true;\n"
                "        _surfaceState.MarkFirstFrameUnavailable(_surfaceMount);\n"
                "        Record(acquired == 0",
                "        _firstFrameLate = true;\n"
                "        _surfaceState.MarkFirstFrameUnavailable(_surfaceMount);\n"
                "        Fault(\"first-frame-timeout\", \"timeout\");\n"
                "        Record(acquired == 0",
            )]),
            ("timeout-calls-stop-capture", WGC, [(
                "        _firstFrameLate = true;\n"
                "        _surfaceState.MarkFirstFrameUnavailable(_surfaceMount);\n"
                "        Record(acquired == 0",
                "        _firstFrameLate = true;\n"
                "        _surfaceState.MarkFirstFrameUnavailable(_surfaceMount);\n"
                "        StopCapture();\n"
                "        Record(acquired == 0",
            )]),
            ("frame-arrival-marked-presented", VIEW, [(
                "            var sequence = System.Threading.Interlocked.Increment(ref _frameSeq);\n"
                "            if (client.StallPreview is not null && e.Session == client.Session)",
                "            var sequence = System.Threading.Interlocked.Increment(ref _frameSeq);\n"
                "            _surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.EmbeddedD3D, sequence);\n"
                "            if (client.StallPreview is not null && e.Session == client.Session)",
            )]),
            ("wgc-frame-arrival-marked-presented", WGC, [(
                "                _pendingFrame = frame;\n"
                "                if (_acquiredSinceSwapChain < int.MaxValue) _acquiredSinceSwapChain++;",
                "                _pendingFrame = frame;\n"
                "                _surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, 1);\n"
                "                if (_acquiredSinceSwapChain < int.MaxValue) _acquiredSinceSwapChain++;",
            )]),
            ("channel-only-token-match", COORDINATOR, [(
                "        if (token.IsEmpty || _mountGeneration != token.MountGeneration ||\n"
                "            _currentToken != token || _currentKey is not { } key)\n"
                "            return false;\n"
                "        return ActiveByClient.TryGetValue(key, out var active) &&\n"
                "               active.Coordinator == this &&\n"
                "               active.Token == token;",
                "        if (token.IsEmpty || _currentKey is not { } key)\n"
                "            return false;\n"
                "        return ActiveByClient.TryGetValue(key, out var active) &&\n"
                "               string.Equals(active.Token.ChannelId, token.ChannelId, StringComparison.OrdinalIgnoreCase);",
            )]),
            ("stale-token-writes-first-frame", COORDINATOR, [(
                "    internal bool MarkFirstFrameUnavailable(SurfaceMountToken token)\n"
                "    {\n"
                "        lock (Gate)\n"
                "        {\n"
                "            if (!MatchesLocked(token) || !_active) return false;",
                "    internal bool MarkFirstFrameUnavailable(SurfaceMountToken token)\n"
                "    {\n"
                "        lock (Gate)\n"
                "        {\n"
                "            if (false) return false;",
            )]),
            ("late-failure-overrides-presented", COORDINATOR, [(
                "            if (_state.FirstFrameState == SurfaceFirstFrameState.Presented) return false;\n"
                "            _state = _state with { FirstFrameState = SurfaceFirstFrameState.Unavailable };",
                "            _state = _state with { FirstFrameState = SurfaceFirstFrameState.Unavailable };",
            )]),
            ("waiting-overrides-presented", COORDINATOR, [(
                "            if (state == SurfaceFirstFrameState.Presented) return false;\n"
                "            if (_state.FirstFrameState == SurfaceFirstFrameState.Presented &&\n"
                "                state is SurfaceFirstFrameState.Waiting or SurfaceFirstFrameState.Unavailable)\n"
                "                return false;\n",
                "            if (state == SurfaceFirstFrameState.Presented) return false;\n",
            )]),
            ("present-marked-before-swap-chain-present", WGC, [(
                "            stage = \"present-swap-chain\";\n"
                "            var result = _swapChain.Present(0, PresentFlags.None);",
                "            stage = \"present-swap-chain\";\n"
                "            _surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, Interlocked.Increment(ref _frames));\n"
                "            var result = _swapChain.Present(0, PresentFlags.None);",
            ), (
                "            var committed = !result.Failure;\n"
                "            var sequence = Interlocked.Increment(ref _frames);\n"
                "            if (committed)\n"
                "                _surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, sequence);\n",
                "            var committed = !result.Failure;\n"
                "            var sequence = Interlocked.Increment(ref _frames);\n",
            )]),
            ("present-marked-before-swap-chain-takeover", WGC, [(
                "            result.CheckError();\n"
                "            if (result.Code != 0) _stallProbe?.Dispose();\n"
                "            var firstForChain = !_swapChainAttached;",
                "            result.CheckError();\n"
                "            _surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, Interlocked.Increment(ref _frames));\n"
                "            if (result.Code != 0) _stallProbe?.Dispose();\n"
                "            var firstForChain = !_swapChainAttached;",
            ), (
                "            var committed = !result.Failure;\n"
                "            var sequence = Interlocked.Increment(ref _frames);\n"
                "            if (committed)\n"
                "                _surfaceState.CommitPresent(_surfaceMount, SurfacePresentationMode.MstscaxCapture, sequence);\n",
                "            var committed = !result.Failure;\n"
                "            var sequence = Interlocked.Increment(ref _frames);\n",
            )]),
            ("render-start-marked-presented", VIEW, [(
                "                        var dirtyResult = dirtyRenderer.TryPresentDirty(",
                "                        _surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.EmbeddedD3D, seq);\n"
                "                        var dirtyResult = dirtyRenderer.TryPresentDirty(",
            )]),
            ("soft-presented-before-await", VIEW, [(
                "                    await operation;",
                "                    _surfaceCoordinator.CommitPresent(mount, SurfacePresentationMode.EmbeddedSoftware, sequence);\n"
                "                    await operation;",
            )]),
            ("avc444-presented-before-native-present", VIEW, [(
                "            var start = System.Diagnostics.Stopwatch.GetTimestamp();\n"
                "            var stall = client.StallPreview;",
                "            _surfaceCoordinator.CommitPresent(_surfaceMount, SurfacePresentationMode.Avc444Direct, seq);\n"
                "            var start = System.Diagnostics.Stopwatch.GetTimestamp();\n"
                "            var stall = client.StallPreview;",
            )]),
            ("direct-success-without-present-flag", VIEW, [(
                "if (gpuPresented && gpuOutcome == DirectTickOutcome.NewDirectFrame)",
                "if (gpuOutcome == DirectTickOutcome.NewDirectFrame)",
            )]),
            ("set-first-frame-can-write-presented", COORDINATOR, [(
                "            if (state == SurfaceFirstFrameState.Presented) return false;\n",
                "",
            )]),
        ]

        for label, file, edits in mutations:
            with self.subTest(mutation=label):
                with self.assertRaises(AssertionError):
                    first_frame_state_guard({file: changed(file, edits)})

    def test_return_timer_and_popout_callbacks_cannot_touch_a_new_mount(self):
        check(PAGE, "ActivateSurfaces", "Interlocked.Increment(ref _pageGeneration)",
              "_pageAlive = true", "StartCacheTimer(pageGeneration)", "BeginReturnTransitions(pageGeneration)",
              "pageGeneration == Volatile.Read(ref _pageGeneration)", "_refreshTimer.Start()")
        check(PAGE, "BeginReturnTransitions", "TimeSpan.FromMilliseconds(840)",
              "tick = (sender, _) =>", "!_pageAlive",
              "pageGeneration != Volatile.Read(ref _pageGeneration)",
              "!ReferenceEquals(sender, _returnTimer)", "_hostsFrozen = false", "UnfreezeHosts()")
        check(PAGE, "DeactivateSurfaces", "_pageAlive = false",
              "Interlocked.Increment(ref _pageGeneration)", "_returnTimer?.Stop()",
              "_returnTimer.Tick -= _returnTimerTick", "_returnTimer = null", "_returnTimerTick = null",
              "UnfreezeHosts()", "cell.CaptureView.Detach()", "cell.SetClient(null)")
        check(PAGE, "PopOutSurface", "var windowTarget = SurfaceIdentity.NewWindowTarget()",
              "SurfaceWindowLease.Shared.TryAcquire(channelId, client.ConnectionInstance,",
              "windowTarget, out var leaseOwner)",
              "VM.MarkSurfacePoppedOut(channelId, true)", "LayoutSurfaces()",
              "new RdpChannelWindow(client, channelId, windowTarget)",
              "createdWindow.Closed +=", "OnPopOutWindowClosed(", "createdWindow.Activate()")
        check(PAGE, "PopOutSurface", "catch (Exception error)", "window?.Close()",
              "FinishPopOutWindowClosed(")
        check(PAGE, "FinishPopOutWindowClosed", "window.DetachView()",
              "var releasedTarget = window?.WindowTarget ?? windowTarget",
              "SurfaceWindowLease.Shared.Release(channelId, connectionInstance, releasedTarget, leaseOwner, out var connectionStillOwned)",
              "currentClient?.ConnectionInstance == connectionInstance", "!connectionStillOwned",
              "VM.MarkSurfacePoppedOut(channelId, false)",
              "_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration)", "LayoutSurfaces()")
        check(CHANNEL_PAGE, "BeginReturnTransition", "if (!_pageAlive || pageGeneration != Volatile.Read(ref _pageGeneration) || !ReferenceEquals(_freezeTransition, board))",
              "return;", "_hostsFrozen = false", "HideFreezeTransition()")
        check(CHANNEL_PAGE, "StartFreezeCacheTimer", "pageGeneration == Volatile.Read(ref _pageGeneration)",
              "RefreshFreezeCache()")
        check(CHANNEL_PAGE, "OnFreezeKeyTick", "if (!_pageAlive || !ReferenceEquals(sender, _freezeKeyWatcher))",
              "sender.Stop()", "return;")
        check(CHANNEL_PAGE, "PopOutSurface", "var windowTarget = SurfaceIdentity.NewWindowTarget()",
              "SurfaceWindowLease.Shared.TryAcquire(channelId, client.ConnectionInstance,",
              "windowTarget, out var leaseOwner)",
              "VM.MarkSurfacePoppedOut(channelId, true)", "RefreshSurface()",
              "new RdpChannelWindow(client, channelId, windowTarget)",
              "createdWindow.Closed +=", "OnPopOutWindowClosed(", "createdWindow.Activate()")
        check(CHANNEL_PAGE, "FinishPopOutWindowClosed", "window.DetachView()",
              "var releasedTarget = window?.WindowTarget ?? windowTarget",
              "SurfaceWindowLease.Shared.Release(channelId, connectionInstance, releasedTarget, leaseOwner, out var connectionStillOwned)",
              "currentClient?.ConnectionInstance == connectionInstance", "!connectionStillOwned",
              "VM.MarkSurfacePoppedOut(channelId, false)",
              "_pageAlive && pageGeneration == Volatile.Read(ref _pageGeneration)", "RefreshSurface()")
        check(CHANNEL_PAGE, "ShowFreezeTransition", "pageGeneration = Volatile.Read(ref _pageGeneration)",
              "if (!_pageAlive || pageGeneration != Volatile.Read(ref _pageGeneration) || !ReferenceEquals(_freezeTransition, board))", "return;",
              "MstscaxSharpFrame.Visibility = Visibility.Collapsed")

    def test_popup_lease_is_owned_by_channel_connection_and_window_target(self):
        self.assertIn("Dictionary<(string ChannelId, long ConnectionInstance, string WindowTarget), object>",
                      source(LEASE))
        check(LEASE, "TryAcquire",
              "var key = (ChannelId: Normalize(channelId), ConnectionInstance: connectionInstance,",
              "WindowTarget: windowTarget.Trim());",
              "if (_owners.ContainsKey(key)) return false;",
              "item.ConnectionInstance == key.ConnectionInstance",
              "string.Equals(item.ChannelId, key.ChannelId, StringComparison.Ordinal))",
              "return false;", "_owners.Add(key, owner);")
        check(LEASE, "Release",
              "var key = (ChannelId: Normalize(channelId), ConnectionInstance: connectionInstance,",
              "WindowTarget: windowTarget.Trim());",
              "connectionStillOwned = _owners.Keys.Any(item =>",
              "item.ConnectionInstance == key.ConnectionInstance",
              "if (!_owners.TryGetValue(key, out var current) || !ReferenceEquals(current, owner))",
              "return false;", "_owners.Remove(key);",
              "connectionStillOwned = _owners.Keys.Any(item =>",
              "item.ConnectionInstance == key.ConnectionInstance")
        check(LEASE, "HasOwner",
              "item.ConnectionInstance == connectionInstance",
              "string.Equals(item.ChannelId, channel, StringComparison.Ordinal))")

    def test_mount_lease_is_the_only_view_token_writer(self):
        lease = source("Services/SurfaceMountLease.cs")
        cs.require_in_order(lease, "Retire(Current);", "Current = owner is null", "lifetime.Mount(channelId,",
                            "lifetime.Mount(owner, channelId,", where="mount replacement")
        cs.require_in_order(lease, "expected.IsEmpty || expected != Current", "Current = default;",
                            "lifetime.Release(expected);", "return expected;", where="retire only the matching token")
        self.assertIn("token == Current && lifetime.IsCurrent(token)", lease)
        self.assertIn("retired != Current && lifetime.CompleteGpuRelease(retired, released)", lease)
        for path in (VIEW, WGC):
            self.assertIn("SurfaceMountToken _surfaceMount => _mountLease.Current;", source(path))
            self.assertNotRegex(source(path), r"_surfaceMount\s*=(?![=>])")

    def test_shared_coordinator_separates_views_but_invalidates_old_mount_on_switch(self):
        self.assertIn("private readonly SurfaceCoordinator _surfaceCoordinator = new();", source(VIEW))
        check(VIEW, "AttachClient", "DetachClient()", "_client = client", "MountSurface(_client)",
              "HookClient(_client)", "AddFrameConsumer()")
        check(VIEW, "MountSurface", "_mountLease.Mount(", "client,",
              "SurfaceIdentity.ForWindow(PartPanel)", "superseded: OnSurfaceSuperseded")
        check(VIEW, "OnSurfaceSuperseded", "!_surfaceMount.Equals(token)", "return;", "DetachClient()")
        check(COORDINATOR, "MountCore",
              "var key = new ClientKey(normalizedChannel, connectionInstance, connectionOwner);",
              "ActiveByClient.TryGetValue(key, out previous);",
              "ActiveByClient[key] = new ActiveMount(this, token, superseded);",
              "previous.Coordinator.MarkSupersededLocked(previous.Token);",
              "callback(previous.Token);")
        check(COORDINATOR, "MatchesLocked", "_mountGeneration != token.MountGeneration",
              "_currentToken != token", "ActiveByClient.TryGetValue(key",
              "active.Coordinator == this", "active.Token == token")
        check(FULLSCREEN, "Enter", "new RdpFullScreenWindow(client)", "_host.IsSurfaceCurrent",
              "_host.AttachClient(client)")
        check(FULLSCREEN, "Enter", "windowWasCurrent = window.View.IsSurfaceCurrent",
              "window.View.DetachClient", "canRestoreHost = windowWasCurrent",
              "ReferenceEquals(current, client)", "_host.AttachClient(client)")
        check(FULLSCREEN_WINDOW, "RdpFullScreenWindow", "View.AttachClient(client)", "catch (Exception error)",
              "view?.DetachClient()")
        for page in (PAGE, CHANNEL_PAGE):
            check(page, "DeactivateSurfaces" if page == PAGE else "OnNavigatedFrom",
                  "Cell0.SetClient(null)" if page == CHANNEL_PAGE else "cell.SetClient(null)")

    def test_popup_construction_activation_and_close_failures_compensate(self):
        window = compact_source(CHANNEL_WINDOW)
        cs.require_in_order(
            window,
            "publicRdpChannelWindow(RdpEmbeddedClientclient,stringchannelId,stringwindowTarget)",
            "try{", "View.AttachClient(client)", "AppWindow.Resize(",
            "WindowNative.GetWindowHandle(this)", "if(hwnd==IntPtr.Zero)throw",
            "View.SetIndependentWindow(true)", "Closed+=",
            "catch(Exceptionerror)", "TryRun(", "View.DetachClient", "Close();", "throw;",
            where="Views/RdpChannelWindow.cs / constructor",
        )
        window_with_strings = compact_source(CHANNEL_WINDOW, keep_strings=True)
        cs.require_in_order(
            window_with_strings,
            "rdp-channel-window.closed-mouse-exit",
            "rdp-channel-window.closed-stop-follow",
            "rdp-channel-window.closed-reset-independent",
            "rdp-channel-window.closed-detach-view",
            "View.DetachClient",
            where="Views/RdpChannelWindow.cs / Closed",
        )
        for page, refresh in ((PAGE, "LayoutSurfaces()"), (CHANNEL_PAGE, "RefreshSurface()")):
            with self.subTest(page=page):
                check(page, "PopOutSurface", "VM.MarkSurfacePoppedOut(channelId, true)", refresh,
                      "new RdpChannelWindow(client, channelId, windowTarget)",
                      "createdWindow.Closed +=", "createdWindow.Activate()", "catch (Exception error)",
                      "window?.Close()", "FinishPopOutWindowClosed(")
                check(page, "FinishPopOutWindowClosed",
                      "try { window.DetachView(); }", "catch (Exception error)",
                      "SurfaceWindowLease.Shared.Release(",
                      "currentClient?.ConnectionInstance == connectionInstance", "!connectionStillOwned",
                      "VM.MarkSurfacePoppedOut(channelId, false)", refresh)
        check(VIEW, "DetachClient", "try", "oldClient.StallPreview?.Invalidate(this)",
              "finally", "UnhookClient(oldClient)",
              "oldClient.RemoveFrameConsumer()", "oldClient.SurfaceLifecycle?.Invoke(false)", "_client = null",
              "ReleaseRenderer(releasingMount, retired: true)")

    def test_reconnect_waits_for_teardown_and_rechecks_the_current_target(self):
        check(VM, "TryStartEmbeddedConnect", "await teardown", "generation == conn.ConnectGeneration",
              "!conn.UserDisconnect", "conn.Client is null", "stillCurrent()", "TryStartEmbeddedConnect(",
              under="if (!conn.Teardown.IsCompleted)")
        check(VM, "TryStartEmbeddedConnect", "ReferenceEquals(conn.Client, client)", "OnEmbedDisconnected(conn, e)",
              under="conn.OnDisconnected = (_, e) =>")
        check(VM, "GetOrCreateCaptureSession", "existing.IsForSurface(surface)", "DisposeCaptureSession(channelId, existing)",
              "new MstscaxCaptureSession(", "ReferenceEquals(surface, GetMstscaxSurface(channelId))",
              "DisposeCaptureSession(channelId, session)")
        check(VM, "DisposeCaptureSession", "_channelCapture.TryRemove(new KeyValuePair<string, MstscaxCaptureSession>",
              "(channelId, expected)", "return;", "Post(session.Dispose,")

    def test_window_close_reaches_native_callback_and_host_teardown(self):
        for cleanup in ("MstscaxCaptureWindow.CloseAll", "VM.DisposeEmbedClient", "VM.DisposeAllMstscaxSurfaces"):
            check("Views/MainWindow.xaml.cs", "MainWindow", cleanup, under="Closed += (_, _) =>")
        check(VM, "DisposeEmbedClient", "ConnectGeneration++", "DisposeSurface(key)")
        check(VM, "DisposeSurface", "conn.Client = null", "client.Connected -= conn.OnConnected",
              "client.Disconnected -= conn.OnDisconnected", "client.Dispose()", "await client.Completion")
        check(CLIENT, "Dispose", "DirectBridge?.Dispose()", "Disconnect()")
        check(CLIENT, "TryBeginConnection", "_completion.Task.IsCompleted", "_callbackRoot = GCHandle.Alloc(this)")
        check(CLIENT, "OnNativeDisconnected", "SetFrameBuffer(Array.Empty<byte>())", "finally",
              "ReleaseCallbackRoot()", "_completion.TrySetResult()")
        check(CLIENT, "ReleaseCallbackRoot", "_callbackRoot.Free()")
        check(VM, "DisposeAllMstscaxSurfaces", "DisposeMstscaxSurface(channelId)")
        check(VM, "DisposeMstscaxSurface", "DisposeCaptureSession(channelId)", "surface?.Dispose()")
        host = "Services/RemoteMstscaxSurface.cs"
        check(host, "StartHostProcess", "_process = Process.Start(")
        check(host, "Dispose", "CloseTransport()", "_process.WaitForExit(", "KillHostProcess()", "_process?.Dispose()")


if __name__ == "__main__":
    unittest.main()
