"""Small source guards for the current C# member and default test list layouts."""

from pathlib import Path
import re


# Match literals before inspecting their contents for comment markers. The fixtures
# include raw JSON, verbatim paths, escaped quotes and character literals.
_TOKEN = re.compile(
    r'(?P<comment>//[^\r\n]*|/\*.*?\*/)'
    r'|(?P<quotes>"{3,}).*?(?P=quotes)|@"(?:""|[^"])*"'
    r'|"(?:\\.|[^"\\\r\n])*"|\'(?:\\.|[^\'\\\r\n])\'', re.S)


def _masked(code):
    """Keep offsets for slicing the original, ignoring syntax inside literals."""
    return _TOKEN.sub(lambda m: " " * len(m[0]), code)


def _condition(condition, symbols):
    """Validate every operand, including those after a false term in a conjunction."""
    enabled = True
    for term in condition.split("&&"):
        name = term.strip()
        if name in ("true", "false"):
            value = name == "true"
        elif (symbols is not None and re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name)
              and isinstance(symbols.get(name), bool)):
            value = symbols[name]
        else:
            raise AssertionError(f"Unknown C# fixture condition: {condition}")
        enabled = enabled and value
    return enabled


def _active(code, symbols=None):
    """Only handle constants and symbols explicitly supplied by the caller's build context."""
    if "#" not in code:
        return code
    output, stack = [], []
    active, start = True, 0
    for directive in re.finditer(r"^[ \t]*#[ \t]*(if|elif|else|endif)\b(.*)$", _masked(code), re.M):
        if active:
            output.append(code[start:directive.start()])
        start = directive.end()
        kind, condition = directive[1], directive[2].strip()
        if kind == "if":
            stack.append((active, False))
        if not stack:
            raise AssertionError("Unmatched C# conditional directive")
        parent, taken = stack.pop()
        if kind == "endif":
            active = parent
            continue
        enabled = kind == "else" or _condition(condition, symbols)
        active = parent and not taken and enabled
        stack.append((parent, taken or active))
    if stack:
        raise AssertionError("Unterminated C# conditional directive")
    return "".join(output) + code[start:]


def read_csharp(path: Path, *, keep_literals: bool = True, symbols=None) -> str:
    def replace(match):
        if match["comment"] is not None:
            return " " + "\n" * match[0].count("\n")
        return match[0] if keep_literals else '""'

    return _active(_TOKEN.sub(replace, path.read_text(encoding="utf-8-sig")), symbols)


def method(code: str, name: str) -> str:
    """Select a block-bodied class member by declaration at class indentation."""
    match = re.search(rf"^    (?:public|private|internal) [^\n(]*\b{re.escape(name)}\([^;{{]*"
                      r"\n    \{[ \t]*\n(.*?)^    \}", _masked(code), re.M | re.S)
    if not match:
        raise AssertionError(f"Missing method body for {name}")
    return " ".join(code[match.start(1):match.end(1)].split())


def _outer_tokens(code):
    """Yield delimiters outside nested expressions, blocks and literals."""
    pairs = {")": "(", "]": "[", "}": "{"}
    stack = []
    for match in re.finditer(r"[][(){};,?]|\|\||&&", _masked(code)):
        token = match[0]
        if token in "([{":
            stack.append(token)
        elif token in pairs:
            if not stack or stack.pop() != pairs[token]:
                raise AssertionError("Unbalanced C# delimiters")
        if not stack:
            yield match
    if stack:
        raise AssertionError("Unclosed C# delimiters")


def statements(code: str, separator: str = ";") -> list[str]:
    """Split fixture statements or array entries, keeping nested blocks as a unit."""
    parts = []
    start = 0
    for match in _outer_tokens(code):
        if match[0] != separator and not (separator == ";" and match[0] == "}"):
            continue
        end = match.start() if separator == "," else match.end()
        part = " ".join(code[start:end].split())
        if part and part != ";":
            parts.append(part)
        start = match.end()
    if tail := code[start:].strip():
        parts.append(" ".join(tail.split()))
    return parts


def assertion_condition(statement: str, name: str) -> str:
    """Require a direct two-argument assertion, ignoring only its diagnostic."""
    if not statement.startswith(name + "(") or not statement.endswith(");"):
        raise AssertionError(f"Expected a direct {name} assertion: {statement}")
    args = statements(statement[len(name) + 1:-2], ",")
    if len(args) != 2:
        raise AssertionError(f"Expected condition and message in {statement}")
    return args[0]


def _special_mode(statement):
    """The leading argument test must exclude zero, even with trailing filters."""
    branch = re.fullmatch(r"if\s*\((.*?)\)\s*(?:\{.*\}|return\b.*;)", statement)
    if not branch:
        return False
    condition = branch[1]
    guard = condition
    for token in _outer_tokens(condition):
        if token[0] in ("||", "?"):
            return False
        if token[0] == "&&" and guard == condition:
            guard = condition[:token.start()]
    return re.fullmatch(
        r'args\.Length\s*(?:>\s*\d+|!=\s*0|(?:==|>=)\s*[1-9]\d*|is (?:[1-9]\d*(?: or [1-9]\d*)*|>\s*0|>=\s*1|not 0))'
        r'|args is \{\s*Length:\s*(?:>\s*0|>=\s*1)\s*\}'
        r'|args is \[\s*(?:""|var \w+|_)(?:\s*,[^\]]*)?\s*\]', guard.strip()) is not None


def default_tests(program: Path, *, asynchronous: bool) -> list[str]:
    """Require a reachable array, direct iteration and a failing process result."""
    code = read_csharp(program, keep_literals=False)
    delegate = "Func<Task>" if asynchronous else "Action"
    invoke = "await test.Run();" if asynchronous else "test.Run();"
    prefix, declaration, body = code.partition(f"var tests = new (string Name, {delegate} Run)[]")
    tests, end, loop = body.partition("\n};")
    if not declaration or not end or not tests.strip().startswith("{"):
        raise AssertionError(f"Missing default test array in {program}")
    for item in statements(prefix):
        if re.search(r"\b(?:return|goto|Environment\.Exit)\b", item) and not _special_mode(item):
            raise AssertionError(f"Default tests may be skipped in {program}: {item}")
    # Ignore console diagnostics, but keep the invocation, catch and exit path together.
    flow = re.sub(r"Console(?:\.Error)?\.WriteLine\([^;]*\);", "", loop.partition("\nstatic ")[0])
    start = "var failures = new List<string>(); foreach (var test in tests) { try { " + invoke
    result = (r" } catch \(Exception \w+\) { failures\.Add\([^;]+\); } } "
              r"if \(failures\.Count > 0\) { return [1-9]\d*; } return 0;")
    if not re.match(re.escape(start) + result, " ".join(flow.split())):
        raise AssertionError(f"Missing default invocation or failure exit in {program}")
    return statements(tests.strip()[1:], ",")
