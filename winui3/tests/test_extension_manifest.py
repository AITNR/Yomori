"""Offline source checks for the restricted extension module. No build or installed app needed."""
from collections import Counter
import ast
import json
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

if __package__:
    from ._csharp_checks import assertion_condition, default_tests, method, read_csharp, statements
else:
    from _csharp_checks import assertion_condition, default_tests, method, read_csharp, statements


WINUI = Path(__file__).resolve().parents[1]
MODULE = WINUI / "src/Yomori.App/Modules/Extensions"
CHECKS = WINUI / "tests/Yomori.LogChecks"
FIXTURE = CHECKS / "ExtensionManifestChecks.cs"


_TERMINATOR = re.compile(
    r"^(?:throw\b|return\b|goto\b|break\b|continue\b|"
    r"(?:(?:global\s*::\s*)?(?:System\s*\.\s*)?Environment\s*\.\s*"
    r"(?:Exit|FailFast)\s*\())"
)
_CONTROL_FLOW = re.compile(r"^(?:if|else|switch|for|foreach|while|do)\b")


def _matching_brace(code, opening):
    depth = 0
    for index in range(opening, len(code)):
        if code[index] == "{":
            depth += 1
        elif code[index] == "}":
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError("Unbalanced C# block")


def _balanced_block(code, start=0):
    opening = code.find("{", start)
    if opening < 0:
        raise AssertionError("Missing C# block")
    return code[opening + 1:_matching_brace(code, opening)]


def _strip_outer_parens(text):
    text = text.strip()
    while text.startswith("(") and _matching_paren(text, 0) == len(text) - 1:
        text = text[1:-1].strip()
    return text


def _opening_paren(code, closing):
    depth = 0
    for index in range(closing, -1, -1):
        if code[index] == ")":
            depth += 1
        elif code[index] == "(":
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError("Unbalanced C# parameter list")


def _top_level_where(header):
    paren = bracket = 0
    for match in re.finditer(r"[()\[\]]|\bwhere\b", header):
        token = match[0]
        if token == "(":
            paren += 1
        elif token == ")":
            paren -= 1
        elif token == "[":
            bracket += 1
        elif token == "]":
            bracket -= 1
        elif paren == 0 and bracket == 0:
            return match.start()
    return -1


def _strip_type_parameters(text):
    text = text.rstrip()
    if not text.endswith(">"):
        return text
    depth = 0
    for index in range(len(text) - 1, -1, -1):
        if text[index] == ">":
            depth += 1
        elif text[index] == "<":
            depth -= 1
            if depth == 0:
                return text[:index].rstrip()
        elif text[index] in ";={}":
            break
    return text


def _local_function_body(statement):
    statement = statement.strip()
    if _CONTROL_FLOW.match(statement) or statement.startswith("{"):
        return None

    paren = bracket = 0
    body = None
    for index, char in enumerate(statement):
        if char == "(":
            paren += 1
        elif char == ")":
            paren -= 1
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket -= 1
        if paren == 0 and bracket == 0:
            if statement.startswith("=>", index):
                body = (index, False)
                break
            if char == "{":
                body = (index, True)
                break
    if body is None:
        return None

    opening, is_block = body
    header = statement[:opening].strip()
    where = _top_level_where(header)
    if where >= 0:
        header = header[:where].strip()
    if not header.endswith(")"):
        return None

    param_open = _opening_paren(header, len(header) - 1)
    declaration = _strip_type_parameters(header[:param_open].strip())
    match = re.search(r"([A-Za-z_]\w*)$", declaration)
    if not match or not declaration[:match.start()].strip() or "=" in declaration:
        return None
    if re.match(
        r"^(?:if|else|for|foreach|while|do|switch|try|catch|finally|"
        r"using|lock|fixed|checked|unchecked|return|throw|goto|break|"
        r"continue|yield|await|new|var)\b",
        declaration,
    ):
        return None

    if is_block:
        closing = _matching_brace(statement, opening)
        if statement[closing + 1:].strip():
            return None
        return statement[:opening + 1] + " " + statement[closing:]
    trailing = ";" if statement.rstrip().endswith(";") else ""
    return statement[:opening] + "=> disabled" + trailing


def _mask_local_function(statement):
    masked = _local_function_body(statement)
    return statement if masked is None else masked


def _mask_delegate_blocks(statement):
    parts = []
    offset = 0
    for match in re.finditer(r"\bdelegate\b", statement):
        if match.start() < offset:
            continue
        index = match.end()
        while index < len(statement) and statement[index].isspace():
            index += 1
        if index < len(statement) and statement[index] == "(":
            index = _matching_paren(statement, index) + 1
            while index < len(statement) and statement[index].isspace():
                index += 1
        if index >= len(statement) or statement[index] != "{":
            continue
        closing = _matching_brace(statement, index)
        parts.append(statement[offset:index + 1])
        parts.append(" ")
        offset = closing
    parts.append(statement[offset:])
    return "".join(parts)


def _mask_lambdas(statement):
    parts = []
    offset = 0
    search = 0
    while True:
        arrow = statement.find("=>", search)
        if arrow < 0:
            parts.append(statement[offset:])
            return "".join(parts)
        body = arrow + 2
        while body < len(statement) and statement[body].isspace():
            body += 1
        if body < len(statement) and statement[body] == "{":
            closing = _matching_brace(statement, body)
            parts.append(statement[offset:body + 1])
            parts.append(" ")
            offset = closing
            search = closing + 1
            continue

        paren = bracket = brace = 0
        index = body
        while index < len(statement):
            char = statement[index]
            if char == "(":
                paren += 1
            elif char == ")":
                if paren == bracket == brace == 0:
                    break
                paren -= 1
            elif char == "[":
                bracket += 1
            elif char == "]":
                if paren == bracket == brace == 0:
                    break
                bracket -= 1
            elif char == "{":
                brace += 1
            elif char == "}":
                if paren == bracket == brace == 0:
                    break
                brace -= 1
            elif char in ",;" and paren == bracket == brace == 0:
                break
            index += 1
        parts.append(statement[offset:body])
        parts.append("disabled")
        offset = index
        search = index


def _mask_callable_bodies(statement):
    masked = _mask_local_function(statement)
    masked = _mask_delegate_blocks(masked)
    return _mask_lambdas(masked)


_CALL_SKIP_KEYWORDS = {
    "if", "for", "foreach", "while", "switch", "using", "lock", "fixed",
    "catch", "when", "sizeof", "typeof", "nameof", "default", "checked",
    "unchecked", "delegate",
}
_DECLARATION_REJECTIONS = {
    "if", "else", "for", "foreach", "while", "do", "switch", "try", "catch",
    "finally", "using", "lock", "fixed", "checked", "unchecked", "return",
    "throw", "goto", "break", "continue", "yield", "await", "new", "delegate",
}


def _is_identifier_token(token):
    return bool(token) and (token[0].isalpha() or token[0] == "_") and \
        all(char.isalnum() or char == "_" for char in token)


def _csharp_tokens(code):
    """Tokenize the executable subset without executing or evaluating C#."""
    tokens = []
    index = 0
    length = len(code)
    operators = (
        ">>>=", "<<=", ">>=", "??=", ">>>", "=>", "==", "!=", "<=", ">=",
        "&&", "||", "??", "?.", "::", "++", "--", "+=", "-=", "*=", "/=",
        "%=", "&=", "|=", "^=", "<<", ">>",
    )

    def skip_string(start):
        prefix = start
        while prefix < length and code[prefix] in "$@":
            prefix += 1
        if prefix >= length or code[prefix] != '"':
            return start + 1
        quote_count = 0
        while prefix + quote_count < length and code[prefix + quote_count] == '"':
            quote_count += 1
        if quote_count >= 3:
            delimiter = '"' * quote_count
            closing = code.find(delimiter, prefix + quote_count)
            return length if closing < 0 else closing + quote_count
        verbatim = "@" in code[start:prefix]
        position = prefix + 1
        while position < length:
            if code[position] == "\\" and not verbatim:
                position += 2
                continue
            if code[position] == '"':
                if verbatim and position + 1 < length and code[position + 1] == '"':
                    position += 2
                    continue
                return position + 1
            position += 1
        return length

    def starts_string(start):
        position = start
        while position < length and code[position] in "$@":
            position += 1
        return position < length and code[position] == '"'

    while index < length:
        char = code[index]
        if char.isspace():
            index += 1
            continue
        if code.startswith("//", index):
            newline = code.find("\n", index + 2)
            index = length if newline < 0 else newline + 1
            continue
        if code.startswith("/*", index):
            closing = code.find("*/", index + 2)
            index = length if closing < 0 else closing + 2
            continue
        if char == '"' or (char in "$@" and starts_string(index)):
            index = skip_string(index)
            tokens.append('""')
            continue
        if char == "'":
            index += 1
            while index < length:
                if code[index] == "\\":
                    index += 2
                elif code[index] == "'":
                    index += 1
                    break
                else:
                    index += 1
            tokens.append("''")
            continue
        if char == "@" and index + 1 < length and (
                code[index + 1].isalpha() or code[index + 1] == "_"):
            index += 1
            start = index
            while index < length and (code[index].isalnum() or code[index] == "_"):
                index += 1
            tokens.append(code[start:index])
            continue
        if char == "\\" and index + 1 < length and code[index + 1] in "uU":
            digits = 4 if code[index + 1] == "u" else 8
            encoded = code[index + 2:index + 2 + digits]
            if len(encoded) == digits and all(
                    digit in "0123456789abcdefABCDEF" for digit in encoded):
                index += 2 + digits
                decoded = [chr(int(encoded, 16))]
                while index < length:
                    if code[index] == "\\" and index + 1 < length and code[index + 1] in "uU":
                        part = 4 if code[index + 1] == "u" else 8
                        value = code[index + 2:index + 2 + part]
                        if len(value) == part and all(
                                digit in "0123456789abcdefABCDEF" for digit in value):
                            decoded.append(chr(int(value, 16)))
                            index += 2 + part
                            continue
                    if code[index].isalnum() or code[index] == "_":
                        decoded.append(code[index])
                        index += 1
                        continue
                    break
                tokens.append("".join(decoded))
                continue
        if char.isalpha() or char == "_":
            start = index
            index += 1
            while index < length and (code[index].isalnum() or code[index] == "_"):
                index += 1
            tokens.append(code[start:index])
            continue
        if char.isdigit():
            start = index
            index += 1
            while index < length and (code[index].isalnum() or code[index] in "_."):
                index += 1
            tokens.append(code[start:index])
            continue
        for operator in operators:
            if code.startswith(operator, index):
                tokens.append(operator)
                index += len(operator)
                break
        else:
            tokens.append(char)
            index += 1
    return tokens


def _match_token(tokens, opening, opener="(", closer=")"):
    depth = 0
    for index in range(opening, len(tokens)):
        if tokens[index] == opener:
            depth += 1
        elif tokens[index] == closer:
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError(f"Unbalanced C# delimiter: {opener}{closer}")


def _match_token_backward(tokens, closing, opener="(", closer=")"):
    depth = 0
    for index in range(closing, -1, -1):
        if tokens[index] == closer:
            depth += 1
        elif tokens[index] == opener:
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError(f"Unbalanced C# delimiter: {opener}{closer}")


def _top_level_statements(tokens):
    parts = []
    stack = []
    start = 0
    pairs = {")": "(", "]": "[", "}": "{"}
    for index, token in enumerate(tokens):
        if token in "([{":
            stack.append(token)
            continue
        if token in ")]}":
            if not stack or stack[-1] != pairs[token]:
                raise AssertionError("Unbalanced C# delimiter")
            stack.pop()
            if token == "}" and not stack:
                parts.append(tokens[start:index + 1])
                start = index + 1
            continue
        if token == ";" and not stack:
            parts.append(tokens[start:index + 1])
            start = index + 1
    if start < len(tokens):
        parts.append(tokens[start:])
    return [part for part in parts if part and part != [";"]]


def _split_top_level(tokens, separator=","):
    parts = []
    stack = []
    start = 0
    pairs = {")": "(", "]": "[", "}": "{"}
    for index, token in enumerate(tokens):
        if token in "([{":
            stack.append(token)
        elif token in ")]}":
            if stack and stack[-1] == pairs[token]:
                stack.pop()
        elif token == separator and not stack:
            parts.append(tokens[start:index])
            start = index + 1
    parts.append(tokens[start:])
    return parts


def _strip_named_argument(tokens):
    if len(tokens) >= 3 and _is_identifier_token(tokens[0]) and tokens[1] == ":":
        return tokens[2:]
    return list(tokens)


def _find_top_level_token(tokens, target):
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    for index, token in enumerate(tokens):
        if token == target and not stack:
            return index
        if token in "([{":
            stack.append(token)
        elif token in ")]}":
            if stack and stack[-1] == pairs[token]:
                stack.pop()
    return None


def _looks_like_type_tokens(tokens):
    if not tokens:
        return False
    identifiers = 0
    for token in tokens:
        if token in ("=", "+", "-", "/", "%", "&&", "||", "??", "=>", "throw",
                     "return", "==", "!=", "+=", "-=", "*=", "/=", "++", "--",
                     ":", ";"):
            return False
        if token in (".", "::", "<", ">", ",", "[", "]", "?", "*", "(", ")"):
            continue
        if _is_identifier_token(token):
            identifiers += 1
            continue
        return False
    return identifiers > 0


def _strip_token_wrappers(tokens):
    result = list(tokens)
    while result and result[-1] == "!":
        result.pop()
    changed = True
    while changed and result:
        changed = False
        while result and result[0] == "(":
            closing = _match_token(result, 0)
            if closing == len(result) - 1:
                result = result[1:-1]
                changed = True
                continue
            if _looks_like_type_tokens(result[1:closing]):
                result = result[closing + 1:]
                changed = True
                continue
            break
        while result and result[-1] == "!":
            result.pop()
    return result


def _qualified_name(tokens):
    cleaned = list(tokens)
    if cleaned[:2] == ["global", "::"]:
        cleaned = cleaned[2:]
    names = []
    expect_name = True
    for token in cleaned:
        if expect_name:
            if not _is_identifier_token(token):
                return None
            names.append(token)
            expect_name = False
        else:
            if token not in (".", "::"):
                return None
            expect_name = True
    if expect_name or not names:
        return None
    return ".".join(names)


def _using_context(tokens):
    """Read leading using directives and return the remaining executable tokens."""
    aliases = {}
    static_imports = set()
    env = {}
    directives = []
    index = 0
    while index < len(tokens):
        start = index
        if tokens[index] == "global" and index + 1 < len(tokens) and tokens[index + 1] == "using":
            index += 1
        if index >= len(tokens) or tokens[index] != "using":
            break
        cursor = index + 1
        depth = 0
        while cursor < len(tokens):
            token = tokens[cursor]
            if token in "([{":
                depth += 1
            elif token in ")]}":
                depth -= 1
            elif token == ";" and depth == 0:
                break
            cursor += 1
        if cursor >= len(tokens) or tokens[cursor] != ";":
            break
        if not _is_using_directive(tokens[start:cursor + 1]):
            break
        directive = tokens[index + 1:cursor]
        directives.append(directive)
        index = cursor + 1
    for directive in directives:
        if directive and directive[0] == "static":
            continue
        equals = _find_top_level_token(directive, "=")
        if equals is not None and equals > 0:
            alias = directive[0]
            target = _qualified_name(directive[equals + 1:])
            if _is_identifier_token(alias) and target:
                aliases[alias] = target
                env[alias] = {"kind": "type-alias", "target": target}
    for directive in directives:
        if not directive or directive[0] != "static":
            continue
        target = _qualified_name(directive[1:])
        if not target:
            continue
        expanded = _expand_type_alias(target.split("."), env)
        target = ".".join(expanded)
        static_imports.add(target)
        if target == "System.Environment":
            env["Exit"] = {"kind": "exit", "name": "Environment.Exit"}
            env["FailFast"] = {"kind": "exit", "name": "Environment.FailFast"}
    return tokens[index:], env, aliases, static_imports


def _is_using_directive(tokens):
    body = list(tokens)
    if body and body[-1] == ";":
        body.pop()
    if not body:
        return False
    index = 0
    if body[0] == "global":
        if len(body) <= 1 or body[1] != "using":
            return False
        index = 1
    if len(body) <= index + 1 or body[index] != "using":
        return False
    directive = body[index + 1:]
    if directive[0] == "static":
        return _qualified_name(directive[1:]) is not None
    if directive[0] in ("var", "(", "await"):
        return False
    equals = _find_top_level_token(directive, "=")
    if equals is not None:
        return equals == 1 and _is_identifier_token(directive[0])
    return _qualified_name(directive) is not None


def _expand_type_alias(names, env):
    expanded = list(names)
    for _ in range(8):
        if not expanded:
            break
        binding = env.get(expanded[0]) if env else None
        if not isinstance(binding, dict) or binding.get("kind") != "type-alias":
            break
        target = [part for part in binding.get("target", "").split(".") if part]
        if not target or expanded[:len(target)] == target:
            break
        expanded = target + expanded[1:]
    return expanded


def _environment_binding(tokens, env=None):
    stripped = _strip_token_wrappers(tokens)
    if not stripped or any(token in ("(", ")") for token in stripped):
        return None
    names = []
    expect_name = True
    for token in stripped:
        if expect_name:
            if not _is_identifier_token(token):
                return None
            names.append(token)
            expect_name = False
        else:
            if token not in (".", "::"):
                return None
            expect_name = True
    if expect_name or not names or names[-1] not in ("Exit", "FailFast"):
        return None
    normalized_prefix = _expand_type_alias(names[:-1], env)
    if normalized_prefix and normalized_prefix[0] == "global" and \
            len(normalized_prefix) > 1 and normalized_prefix[1] == "System":
        normalized_prefix = normalized_prefix[1:]
    if normalized_prefix in (["Environment"], ["System", "Environment"]):
        return {"kind": "exit", "name": "Environment." + names[-1]}
    if len(names) == 1 and names[0] in ("Exit", "FailFast") and env:
        binding = env.get(names[0])
        if isinstance(binding, dict) and binding.get("kind") == "exit":
            return binding
    return None


def _parameters_from_tokens(tokens):
    if not tokens:
        return []
    names = []
    for part in _split_top_level(tokens, ","):
        if not part:
            continue
        equals = _find_top_level_token(part, "=")
        if equals is not None:
            part = part[:equals]
        identifiers = [token for token in part if _is_identifier_token(token)]
        names.append(identifiers[-1] if identifiers else None)
    return names


def _lambda_parameters(header):
    if len(header) == 1 and _is_identifier_token(header[0]):
        return [header[0]]
    if header and header[0] == "(" and _match_token(header, 0) == len(header) - 1:
        return _parameters_from_tokens(header[1:-1])
    return []


def _group_binding(bindings):
    present = [binding for binding in bindings if binding]
    if not present:
        return None
    if len(present) == 1:
        return present[0]
    return {"kind": "group", "bindings": present}


def _container_binding(items):
    present = [binding for binding in items if binding]
    if not present:
        return None
    return {"kind": "container", "items": present}


def _binding_has_exit(binding, seen=None):
    if not binding:
        return False
    if seen is None:
        seen = set()
    key = id(binding)
    if key in seen:
        return False
    seen.add(key)
    kind = binding.get("kind")
    if kind == "exit":
        return True
    if kind == "group":
        return any(_binding_has_exit(item, seen) for item in binding.get("bindings", []))
    if kind == "container":
        return any(_binding_has_exit(item, seen) for item in binding.get("items", []))
    return False


def _callee_tokens(tokens, open_index):
    if open_index < 0 or open_index >= len(tokens) or tokens[open_index] != "(":
        return []
    end = open_index - 1
    while end >= 0 and tokens[end] == "!":
        end -= 1
    if end < 0:
        return []
    if tokens[end] == ">":
        depth = 0
        start = end
        while start >= 0:
            if tokens[start] == ">":
                depth += 1
            elif tokens[start] == "<":
                depth -= 1
                if depth == 0:
                    end = start - 1
                    break
            start -= 1
        while end >= 0 and tokens[end] == "!":
            end -= 1
    if end < 0:
        return []
    if _is_identifier_token(tokens[end]):
        start = end
        while start >= 2 and tokens[start - 1] in (".", "?.", "::") and \
                _is_identifier_token(tokens[start - 2]):
            start -= 2
        return tokens[start:end + 1]
    return []


def _is_background_callee(callee):
    names = [token for token in callee if token not in (".", "?.", "::")]
    if names in (["Task"], ["Task", "Run"], ["Task", "Factory", "StartNew"],
                 ["System", "Threading", "Tasks", "Task", "Run"],
                 ["System", "Threading", "Tasks", "Task", "Factory", "StartNew"]):
        return "task"
    if names in (["Thread"], ["System", "Threading", "Thread"]):
        return "thread"
    if names in (["ThreadPool", "QueueUserWorkItem"],
                 ["System", "Threading", "ThreadPool", "QueueUserWorkItem"]):
        return "thread"
    return None


def _literal_index(tokens):
    if len(tokens) != 1:
        return None
    match = re.fullmatch(r"(\d[\d_]*)", tokens[0])
    if not match:
        return None
    return int(match.group(1).replace("_", ""))


def _resolve_receiver_tokens(tokens, end, env, visiting):
    while end >= 0 and tokens[end] == "!":
        end -= 1
    if end < 0:
        return None
    if _is_identifier_token(tokens[end]):
        start = end
        while start >= 2 and tokens[start - 1] in (".", "?.", "::") and \
                _is_identifier_token(tokens[start - 2]):
            start -= 2
        return _resolve_binding_tokens(tokens[start:end + 1], env, visiting)
    if tokens[end] == ")":
        opening = _match_token_backward(tokens, end)
        return _resolve_binding_tokens(tokens[opening + 1:end], env, visiting)
    if tokens[end] == "]":
        opening = _match_token_backward(tokens, end, "[", "]")
        return _binding_from_expression(tokens[:opening + 1] + tokens[opening:end + 1],
                                        env, visiting)
    return None


def _resolve_binding_tokens(tokens, env, visiting):
    stripped = _strip_token_wrappers(tokens)
    if not stripped:
        return None
    callable_binding = _callable_literal_from_tokens(stripped, env)
    if callable_binding:
        return callable_binding
    if len(stripped) == 1 and _is_identifier_token(stripped[0]):
        binding = env.get(stripped[0])
        return binding if isinstance(binding, dict) and binding.get("kind") != "type-alias" else None
    if len(stripped) >= 3 and stripped[-1] in ("Invoke", "DynamicInvoke") and \
            stripped[-2] in (".", "?."):
        return _resolve_receiver_tokens(stripped, len(stripped) - 3, env, visiting)
    exit_binding = _environment_binding(stripped, env)
    if exit_binding:
        return exit_binding
    if stripped[0] == "new":
        return _binding_from_expression(stripped, env, visiting)
    return _binding_from_expression(stripped, env, visiting)


def _callable_return_binding(binding, env, visiting, arguments=None):
    if not binding:
        return None
    kind = binding.get("kind")
    if kind == "group":
        return _group_binding([
            _callable_return_binding(item, env, visiting, arguments)
            for item in binding.get("bindings", [])
        ])
    if kind == "container":
        return _group_binding([
            _callable_return_binding(item, env, visiting, arguments)
            for item in binding.get("items", [])
        ])
    if kind != "callable":
        return None
    key = id(binding)
    if key in visiting or len(visiting) > 64:
        return None
    visiting.add(key)
    try:
        effective = dict(binding.get("captured", {}))
        effective.update(env)
        _bind_callable_arguments(binding, effective, arguments, visiting)
        if binding.get("expression"):
            return _binding_from_expression(binding.get("body", []), effective, visiting)
        expressions = _collect_return_expressions(binding.get("body", []))
        return _group_binding([
            _binding_from_expression(expression, effective, visiting)
            for expression in expressions
        ])
    finally:
        visiting.remove(key)


def _bind_callable_arguments(binding, effective, arguments, visiting):
    parameters = binding.get("params") or []
    if not parameters or not arguments:
        return
    named = {}
    positional = []
    for argument in arguments:
        if len(argument) >= 2 and _is_identifier_token(argument[0]) and argument[1] == ":":
            named[argument[0]] = argument[2:]
        else:
            positional.append(argument)
    for index, name in enumerate(parameters):
        if not name or name == "_":
            continue
        argument = named.get(name)
        if argument is None and index < len(positional):
            argument = positional[index]
        if argument is None:
            effective.pop(name, None)
            continue
        argument_binding = _binding_from_expression(argument, effective, visiting)
        if argument_binding is None:
            effective.pop(name, None)
        else:
            effective[name] = argument_binding


def _collect_return_expressions(tokens):
    results = []
    for part in _top_level_statements(tokens):
        if not part:
            continue
        if part[0] == "return":
            expression = list(part[1:])
            if expression and expression[-1] == ";":
                expression.pop()
            if expression:
                results.append(expression)
            continue
        if part[0] == "if":
            _collect_nested_returns(part, results)
        elif part[0] in ("try", "catch", "finally", "else", "checked", "unchecked",
                         "unsafe", "using", "lock", "fixed", "for", "foreach", "while",
                         "do", "switch") or part[0] == "{":
            _collect_nested_returns(part, results)
    return results


def _collect_nested_returns(tokens, results):
    index = 0
    while index < len(tokens):
        token = tokens[index]
        if token == "{":
            closing = _match_token(tokens, index, "{", "}")
            results.extend(_collect_return_expressions(tokens[index + 1:closing]))
            index = closing + 1
            continue
        if token == "return":
            expression = []
            index += 1
            depth = 0
            while index < len(tokens):
                current = tokens[index]
                if current in "([{":
                    depth += 1
                elif current in ")]}":
                    if depth == 0:
                        break
                    depth -= 1
                elif current == ";" and depth == 0:
                    break
                expression.append(current)
                index += 1
            if expression:
                results.append(expression)
            continue
        index += 1


def _binding_from_expression(tokens, env, visiting=None):
    if visiting is None:
        visiting = set()
    stripped = _strip_token_wrappers(tokens)
    if not stripped:
        return None
    callable_binding = _callable_literal_from_tokens(stripped, env)
    if callable_binding:
        return callable_binding

    for index, token in enumerate(stripped):
        if token == "?" and not _is_nullable_type_question(stripped, index):
            colon = _matching_ternary_colon(stripped, index)
            if colon is not None and _ternary_alternative_end(stripped, colon) == len(stripped):
                return _group_binding([
                    _binding_from_expression(stripped[index + 1:colon], env, visiting),
                    _binding_from_expression(stripped[colon + 1:], env, visiting),
                ])

    coalesce = _find_top_level_token(stripped, "??")
    if coalesce is not None and coalesce > 0:
        return _group_binding([
            _binding_from_expression(stripped[:coalesce], env, visiting),
            _binding_from_expression(stripped[coalesce + 1:], env, visiting),
        ])

    switch_index = _find_top_level_token(stripped, "switch")
    if switch_index is not None and switch_index + 1 < len(stripped) and \
            stripped[switch_index + 1] == "{" and \
            _match_token(stripped, switch_index + 1, "{", "}") == len(stripped) - 1:
        arms = _split_top_level(stripped[switch_index + 2:-1], ",")
        return _group_binding([
            _binding_from_expression(arm[arm.index("=>") + 1:], env, visiting)
            for arm in arms if "=>" in arm
        ])

    if stripped[0] == "[" and _match_token(stripped, 0, "[", "]") == len(stripped) - 1:
        return _container_binding([
            _container_item_binding(item, env, visiting)
            for item in _split_top_level(stripped[1:-1], ",")
        ])
    if stripped[0] == "{" and _match_token(stripped, 0, "{", "}") == len(stripped) - 1:
        return _container_binding([
            _container_item_binding(item, env, visiting)
            for item in _split_top_level(stripped[1:-1], ",")
        ])

    if stripped[0] == "new":
        brace = _find_top_level_token(stripped, "{")
        if brace is not None and _match_token(stripped, brace, "{", "}") == len(stripped) - 1:
            return _container_binding([
                _container_item_binding(item, env, visiting)
                for item in _split_top_level(stripped[brace + 1:-1], ",")
            ])
        opening = _find_constructor_open(stripped)
        if opening is not None and _match_token(stripped, opening) == len(stripped) - 1:
            arguments = stripped[opening + 1:-1]
            parts = _split_top_level(arguments, ",") if arguments else []
            callable_binding = _callable_literal_from_tokens(
                _strip_named_argument(parts[0]), env) if parts else None
            if callable_binding:
                return callable_binding
            return _group_binding([
                _binding_from_expression(_strip_named_argument(part), env, visiting)
                for part in parts
            ])
        return None

    if _find_top_level_token(stripped, ",") is not None:
        return _container_binding([
            _binding_from_expression(part, env, visiting)
            for part in _split_top_level(stripped, ",")
        ])

    exit_binding = _environment_binding(stripped, env)
    if exit_binding:
        return exit_binding

    if len(stripped) == 1 and _is_identifier_token(stripped[0]):
        binding = env.get(stripped[0])
        if isinstance(binding, dict) and binding.get("kind") != "type-alias":
            return binding
        return None

    if stripped[-1] == ")":
        opening = _match_token_backward(stripped, len(stripped) - 1)
        if opening > 0 and (stripped[opening - 1] in (")", "]", ">") or
                            _is_identifier_token(stripped[opening - 1])):
            callee = _resolve_callee_tokens(stripped, opening, env, visiting)
            if callee:
                arguments = _split_top_level(stripped[opening + 1:-1], ",") \
                    if opening + 1 < len(stripped) - 1 else []
                return _callable_return_binding(callee, env, visiting, arguments)

    if stripped[-1] == "]":
        opening = _match_token_backward(stripped, len(stripped) - 1, "[", "]")
        receiver = _binding_from_expression(stripped[:opening], env, visiting)
        if receiver and receiver.get("kind") == "container":
            index = _literal_index(stripped[opening + 1:-1])
            items = receiver.get("items", [])
            if index is not None and 0 <= index < len(items):
                return items[index]
        return receiver

    return None


def _container_item_binding(tokens, env, visiting):
    equals = _find_top_level_token(tokens, "=")
    if equals is not None and equals > 0:
        tokens = tokens[equals + 1:]
    if tokens[:2] == [".", "."]:
        tokens = tokens[2:]
    elif tokens and tokens[0] == "..":
        tokens = tokens[1:]
    return _binding_from_expression(tokens, env, visiting)


def _resolve_callee_tokens(tokens, open_index, env, visiting):
    if open_index <= 0 or open_index >= len(tokens) or tokens[open_index] != "(":
        return None
    end = open_index - 1
    while end >= 0 and tokens[end] == "!":
        end -= 1
    if end < 0:
        return None
    if tokens[end] == ">":
        depth = 0
        start = end
        while start >= 0:
            if tokens[start] == ">":
                depth += 1
            elif tokens[start] == "<":
                depth -= 1
                if depth == 0:
                    end = start - 1
                    break
            start -= 1
        while end >= 0 and tokens[end] == "!":
            end -= 1
    if end < 0:
        return None
    if tokens[end] == "]":
        opening = _match_token_backward(tokens, end, "[", "]")
        receiver = _binding_from_expression(tokens[:opening], env, visiting)
        if receiver and receiver.get("kind") == "container":
            index = _literal_index(tokens[opening + 1:end])
            items = receiver.get("items", [])
            if index is not None and 0 <= index < len(items):
                return items[index]
        return receiver
    if tokens[end] == ")":
        opening = _match_token_backward(tokens, end)
        if opening > 0 and (tokens[opening - 1] in (")", "]", ">") or
                            _is_identifier_token(tokens[opening - 1])):
            inner = _resolve_callee_tokens(tokens, opening, env, visiting)
            if inner:
                arguments = _split_top_level(tokens[opening + 1:end], ",") \
                    if opening + 1 < end else []
                return _callable_return_binding(inner, env, visiting, arguments)
        return _binding_from_expression(tokens[opening + 1:end], env, visiting)
    if _is_identifier_token(tokens[end]):
        if tokens[end] in ("Invoke", "DynamicInvoke") and end >= 2 and \
                tokens[end - 1] in (".", "?."):
            return _binding_from_expression(tokens[:end - 1], env, visiting)
        start = end
        while start >= 2 and tokens[start - 1] in (".", "?.", "::") and \
                _is_identifier_token(tokens[start - 2]):
            start -= 2
        return _resolve_binding_tokens(tokens[start:end + 1], env, visiting)
    return None


def _find_constructor_open(tokens):
    angle = 0
    for index in range(1, len(tokens)):
        token = tokens[index]
        if token == "<":
            angle += 1
        elif token == ">" and angle:
            angle -= 1
        elif token == "(" and angle == 0:
            return index
    return None


def _callable_literal_from_tokens(tokens, env):
    stripped = _strip_token_wrappers(tokens)
    modifiers = 0
    while modifiers < len(stripped) and stripped[modifiers] in ("async", "static"):
        modifiers += 1
    candidate = stripped[modifiers:]
    if not candidate:
        return None
    if candidate[0] == "delegate":
        index = 1
        parameters = []
        if index < len(candidate) and candidate[index] == "(":
            closing = _match_token(candidate, index)
            parameters = _parameters_from_tokens(candidate[index + 1:closing])
            index = closing + 1
        if index < len(candidate) and candidate[index] == "{":
            closing = _match_token(candidate, index, "{", "}")
            if closing == len(candidate) - 1:
                return {
                    "kind": "callable",
                    "params": parameters,
                    "body": candidate[index + 1:closing],
                    "expression": False,
                    "captured": dict(env),
                }
        return None
    arrow = _find_top_level_token(candidate, "=>")
    if arrow is None or arrow == 0:
        return None
    header = candidate[:arrow]
    if len(header) == 1:
        if not _is_identifier_token(header[0]) or header[0] in ("true", "false", "null"):
            return None
    elif header[0] == "(" and _match_token(header, 0) == len(header) - 1:
        pass
    else:
        return None
    parameters = _lambda_parameters(header)
    body = candidate[arrow + 1:]
    if not body:
        return None
    if body[0] == "{":
        closing = _match_token(body, 0, "{", "}")
        if closing != len(body) - 1:
            return None
        return {
            "kind": "callable",
            "params": parameters,
            "body": body[1:closing],
            "expression": False,
            "captured": dict(env),
        }
    return {
        "kind": "callable",
        "params": parameters,
        "body": body,
        "expression": True,
        "captured": dict(env),
    }


def _switch_expression_ranges(tokens):
    ranges = []
    for index, token in enumerate(tokens[:-1]):
        if token == "switch" and tokens[index + 1] == "{":
            closing = _match_token(tokens, index + 1, "{", "}")
            ranges.append((index + 1, closing))
    return ranges


def _inside_ranges(index, ranges):
    return any(start <= index < end for start, end in ranges)


def _switch_arm_arrow(tokens, index, switch_ranges):
    for opening, closing in switch_ranges:
        if opening < index < closing:
            brace = paren = bracket = 0
            for token in tokens[opening + 1:index]:
                if token == "{":
                    brace += 1
                elif token == "}":
                    brace -= 1
                elif token == "(":
                    paren += 1
                elif token == ")":
                    paren -= 1
                elif token == "[":
                    bracket += 1
                elif token == "]":
                    bracket -= 1
            if brace == paren == bracket == 0:
                return True
    return False


def _lambda_expression_end(tokens, start):
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    for index in range(start, len(tokens)):
        token = tokens[index]
        if token in "([{":
            stack.append(token)
        elif token in ")]}":
            if stack and stack[-1] == pairs[token]:
                stack.pop()
            elif not stack:
                return index
        elif token in (",", ";") and not stack:
            return index
    return len(tokens)


def _callable_literal_ranges(tokens, switch_ranges):
    ranges = []
    for index, token in enumerate(tokens):
        if token == "delegate":
            cursor = index + 1
            if cursor < len(tokens) and tokens[cursor] == "(":
                cursor = _match_token(tokens, cursor) + 1
            if cursor < len(tokens) and tokens[cursor] == "{":
                closing = _match_token(tokens, cursor, "{", "}")
                ranges.append((cursor + 1, closing))
    for index, token in enumerate(tokens):
        if token != "=>" or _switch_arm_arrow(tokens, index, switch_ranges):
            continue
        previous = index - 1
        if previous < 0:
            continue
        before = tokens[previous]
        if before == ")":
            opening = _match_token_backward(tokens, previous)
            if opening > 0:
                modifier = tokens[opening - 1]
                if modifier not in ("(", ",", "=", "?", ":", "{", ";",
                                    "return", "async", "static", "=>"):
                    continue
        elif before in ("true", "false", "null") or not _is_identifier_token(before):
            continue
        body = index + 1
        if body < len(tokens) and tokens[body] == "{":
            closing = _match_token(tokens, body, "{", "}")
            ranges.append((body + 1, closing))
        else:
            ranges.append((body, _lambda_expression_end(tokens, body)))
    return ranges


def _is_nullable_type_question(tokens, index):
    if index + 2 >= len(tokens):
        return False
    return _is_identifier_token(tokens[index + 1]) and \
        tokens[index + 2] in ("=", ",", ")", ";", "{")


def _matching_ternary_colon(tokens, question):
    depth = 0
    nested = 0
    for index in range(question + 1, len(tokens)):
        token = tokens[index]
        if token in "([{":
            depth += 1
        elif token in ")]}":
            if depth == 0:
                return None
            depth -= 1
        elif depth == 0:
            if token in (";", ","):
                return None
            if token == "?" and not _is_nullable_type_question(tokens, index):
                nested += 1
            elif token == ":":
                if nested == 0:
                    return index
                nested -= 1
    return None


def _ternary_alternative_end(tokens, colon):
    depth = 0
    nested = 0
    for index in range(colon + 1, len(tokens)):
        token = tokens[index]
        if token in "([{":
            depth += 1
        elif token in ")]}":
            if depth == 0:
                return index
            depth -= 1
        elif depth == 0:
            if token in (";", ","):
                return index
            if token == "?" and not _is_nullable_type_question(tokens, index):
                nested += 1
            elif token == ":":
                if nested == 0:
                    return index
                nested -= 1
    return len(tokens)


def _strip_where_clause(tokens):
    depth = 0
    pairs = {")": "(", "]": "[", "}": "{", ">": "<"}
    for index, token in enumerate(tokens):
        if token in ("(", "[", "{", "<"):
            depth += 1
        elif token in pairs:
            if depth:
                depth -= 1
        elif token == "where" and depth == 0:
            return tokens[:index]
    return tokens


def _parse_local_function_tokens(tokens, env):
    statement = list(tokens)
    if statement and statement[-1] == ";":
        statement.pop()
    if not statement or statement[0] in _DECLARATION_REJECTIONS:
        return None
    arrow = _find_top_level_token(statement, "=>")
    brace = _find_top_level_token(statement, "{")
    if arrow is not None and (brace is None or arrow < brace):
        body_start, is_block = arrow + 1, False
        header = statement[:arrow]
        body_end = len(statement)
    elif brace is not None:
        closing = _match_token(statement, brace, "{", "}")
        if closing != len(statement) - 1:
            return None
        body_start, body_end, is_block = brace + 1, closing, True
        header = statement[:brace]
    else:
        return None
    if not header or header[-1] != ")":
        header = _strip_where_clause(header)
        if not header or header[-1] != ")":
            return None
    parameter_open = _match_token_backward(header, len(header) - 1)
    declaration = header[:parameter_open]
    if not declaration or any(token in ("=", ".") for token in declaration):
        return None
    while declaration and declaration[-1] == ">":
        angle = 0
        for index in range(len(declaration) - 1, -1, -1):
            if declaration[index] == ">":
                angle += 1
            elif declaration[index] == "<":
                angle -= 1
                if angle == 0:
                    declaration = declaration[:index]
                    break
        break
    if not declaration or not _is_identifier_token(declaration[-1]) or \
            len(declaration) == 1 or declaration[0] in _DECLARATION_REJECTIONS:
        return None
    name = declaration[-1]
    parameter_tail = header[parameter_open:]
    if any(token == "=>" for token in parameter_tail):
        return None
    parameters = _parameters_from_tokens(header[parameter_open + 1:-1])
    env[name] = {
        "kind": "callable",
        "params": parameters,
        "body": statement[body_start:body_end],
        "expression": not is_block,
        "captured": dict(env),
    }
    return name


def _is_declaration_prefix(tokens):
    if not tokens or not _is_identifier_token(tokens[-1]):
        return False
    if len(tokens) == 1:
        return tokens[0] not in _DECLARATION_REJECTIONS
    prefix = tokens[:-1]
    if tokens[0] in _DECLARATION_REJECTIONS:
        return False
    allowed = (".", "::", "<", ">", ",", "[", "]", "?", "*", "(", ")")
    return all(_is_identifier_token(token) or token in allowed for token in prefix)


def _starts_another_declarator(tokens):
    depth = 0
    for token in tokens:
        if token in "([{":
            depth += 1
        elif token in ")]}":
            if depth:
                depth -= 1
        elif depth == 0:
            if token == ",":
                return False
            if token == "=":
                return True
    return False


def _is_coalescing_throw(tokens, index):
    previous = index - 1
    while previous >= 0 and tokens[previous] in ("(", "!"):
        previous -= 1
    return previous >= 0 and tokens[previous] == "??"


class _ExecutableFlowAnalyzer:
    def __init__(self):
        self.issues = []
        self._exit_only = False

    def scan(self, code):
        raw = _csharp_tokens(code)
        env = {}
        directives = []
        kept = []
        for part in _top_level_statements(raw):
            if _is_using_directive(part):
                directives.extend(part)
            else:
                kept.extend(part)
        _, env, _, _ = _using_context(directives)
        tokens, _, _, _ = _using_context(kept)
        self._scan_tokens(tokens, env, set(), report=True)
        return self.issues

    def _report(self, kind, text):
        item = f"{kind}: {text}"
        if item not in self.issues:
            self.issues.append(item)

    def _binding_terminates(self, binding, env, visiting, arguments=None):
        if not binding:
            return False
        kind = binding.get("kind")
        if kind == "exit":
            return True
        if kind == "group":
            return any(self._binding_terminates(item, env, visiting, arguments)
                       for item in binding.get("bindings", []))
        if kind == "container":
            return any(self._binding_terminates(item, env, visiting, arguments)
                       for item in binding.get("items", []))
        if kind != "callable":
            return False
        key = id(binding)
        if key in visiting or len(visiting) > 64:
            return False
        visiting.add(key)
        try:
            effective = dict(binding.get("captured", {}))
            effective.update(env)
            _bind_callable_arguments(binding, effective, arguments, visiting)
            if binding.get("expression"):
                exits, conditional, plain = self._expression_findings(
                    binding.get("body", []), effective, visiting)
                return bool(exits or conditional or plain)
            return self._scan_tokens(binding.get("body", []), effective, visiting, report=False)
        finally:
            visiting.remove(key)

    def _binding_process_exits(self, binding, env, visiting, arguments=None):
        if not binding:
            return False
        kind = binding.get("kind")
        if kind == "exit":
            return True
        if kind == "group":
            return any(self._binding_process_exits(item, env, visiting, arguments)
                       for item in binding.get("bindings", []))
        if kind == "container":
            return any(self._binding_process_exits(item, env, visiting, arguments)
                       for item in binding.get("items", []))
        if kind != "callable":
            return False
        key = id(binding)
        if key in visiting or len(visiting) > 64:
            return False
        visiting.add(key)
        previous = self._exit_only
        self._exit_only = True
        try:
            effective = dict(binding.get("captured", {}))
            effective.update(env)
            _bind_callable_arguments(binding, effective, arguments, visiting)
            if binding.get("expression"):
                exits, _, _ = self._expression_findings(
                    binding.get("body", []), effective, visiting)
                return bool(exits)
            return self._scan_tokens(binding.get("body", []), effective, visiting, report=False)
        finally:
            self._exit_only = previous
            visiting.remove(key)

    def _expression_findings(self, tokens, env, visiting):
        switch_ranges = _switch_expression_ranges(tokens)
        callable_ranges = _callable_literal_ranges(tokens, switch_ranges)
        throw_indices = [
            index for index, token in enumerate(tokens)
            if token == "throw" and not _inside_ranges(index, callable_ranges)
        ]
        throw_indices = [
            index for index in throw_indices
            if not _is_coalescing_throw(tokens, index)
        ]
        conditional_throws = set()
        for opening, closing in switch_ranges:
            for index in throw_indices:
                if opening < index < closing:
                    conditional_throws.add(index)
        for index, token in enumerate(tokens):
            if token != "?" or _inside_ranges(index, callable_ranges) or \
                    _is_nullable_type_question(tokens, index):
                continue
            colon = _matching_ternary_colon(tokens, index)
            if colon is None:
                continue
            end = _ternary_alternative_end(tokens, colon)
            for throw_index in throw_indices:
                if index < throw_index < end:
                    conditional_throws.add(throw_index)
        plain_throws = [
            index for index in throw_indices
            if index not in conditional_throws
        ]

        exits = []
        for index, token in enumerate(tokens):
            if token != "(" or _inside_ranges(index, callable_ranges):
                continue
            if index > 0 and tokens[index - 1] in _CALL_SKIP_KEYWORDS:
                continue
            closing = _match_token(tokens, index)
            arguments = _split_top_level(tokens[index + 1:closing], ",") \
                if index + 1 < closing else []
            callee = _callee_tokens(tokens, index)
            background = _is_background_callee(callee)
            if background:
                for argument in arguments:
                    binding = _binding_from_expression(
                        _strip_named_argument(argument), env, visiting)
                    if binding and self._binding_process_exits(binding, env, visiting):
                        exits.append(f"{background} callback")
            binding = _resolve_callee_tokens(tokens, index, env, visiting)
            if binding:
                if binding.get("kind") == "exit" or \
                        self._binding_terminates(binding, env, visiting, arguments):
                    exits.append("invoked " + binding.get("name", "terminating callable"))
            elif not background:
                for argument in arguments:
                    binding = _binding_from_expression(
                        _strip_named_argument(argument), env, visiting)
                    if binding and _binding_has_exit(binding):
                        exits.append("Environment.Exit method group")
        return exits, list(conditional_throws), plain_throws

    def _scan_expression(self, tokens, env, visiting, report, catchable=False):
        exits, conditional, plain = self._expression_findings(tokens, env, visiting)
        if report:
            for item in exits:
                self._report("early exit", item)
            if conditional and not catchable:
                self._report("conditional throw expression", "throw")
        if self._exit_only:
            return bool(exits)
        return bool(exits or (not catchable and (conditional or plain)))

    def _scan_assignment(self, tokens, env, visiting, report, catchable=False):
        statement = list(tokens)
        if statement and statement[-1] == ";":
            statement.pop()
        equals = _find_top_level_token(statement, "=")
        operator = "="
        if equals is None:
            for candidate in ("??=", "+=", "-=", "|=", "&=", "^="):
                equals = _find_top_level_token(statement, candidate)
                if equals is not None:
                    operator = candidate
                    break
        if equals is None or equals == 0:
            return None
        left = statement[:equals]
        right = statement[equals + 1:]

        deconstruction = _deconstruction_targets(left)
        if deconstruction is not None:
            elements = _deconstruction_values(right)
            escapes = self._scan_expression(right, env, visiting, report, catchable)
            for position, names in enumerate(deconstruction):
                element = elements[position] if position < len(elements) else []
                binding = _binding_from_expression(element, env, visiting) if element else None
                for name in names:
                    self._store_assignment(name, binding, operator, env, visiting, report)
            return escapes

        if operator == "=":
            nested = _find_top_level_token(right, "=")
            if nested is not None and nested > 0 and left and _is_identifier_token(left[-1]):
                escaped = self._scan_assignment(
                    right + [";"], env, visiting, report, catchable)
                stored = right[nested - 1]
                binding = env.get(stored) if _is_identifier_token(stored) else None
                self._store_assignment(
                    left[-1], binding, operator, env, visiting, report)
                return escaped

        target = _strip_token_wrappers(left)
        target_type = [token for token in target[:-1] if _is_identifier_token(token)]
        if report and operator == "=" and right[:2] == ["new", "("] and \
                target_type and target_type[-1] in ("Thread", "Task"):
            binding = _binding_from_expression(right, env, visiting)
            if binding and self._binding_process_exits(binding, env, visiting):
                self._report("early exit", target_type[-1].lower() + " callback")

        if not _is_declaration_prefix(target):
            return None
        name = target[-1]
        segments = []
        start = 0
        depth = 0
        for index, token in enumerate(right):
            if token in "([{":
                depth += 1
            elif token in ")]}":
                if depth:
                    depth -= 1
            elif token == "," and depth == 0 and _starts_another_declarator(right[index + 1:]):
                segments.append(right[start:index])
                start = index + 1
        segments.append(right[start:])

        escapes = False
        declarations = [(name, segments[0])]
        for segment in segments[1:]:
            nested = _find_top_level_token(segment, "=")
            if nested is None or nested == 0 or segment[nested - 1] in _DECLARATION_REJECTIONS:
                continue
            declarations.append((segment[nested - 1], segment[nested + 1:]))
        for declared, expression in declarations:
            binding = _binding_from_expression(expression, env, visiting)
            escapes |= self._scan_expression(expression, env, visiting, report, catchable)
            self._store_assignment(declared, binding, operator, env, visiting, report)
        return escapes

    def _store_assignment(self, name, binding, operator, env, visiting, report):
        existing = env.get(name)
        if operator in ("+=", "-="):
            if binding:
                if operator == "+=":
                    env[name] = _group_binding([existing, binding])
                elif existing:
                    env[name] = existing
                if report and _binding_has_exit(binding):
                    self._report("early exit", "Environment.Exit method group")
                return
            if existing:
                env[name] = existing
            return
        if operator == "??=" and binding is None:
            return
        if binding:
            env[name] = binding
            if report and _binding_has_exit(binding):
                self._report("early exit", "Environment.Exit method group")
        elif operator not in ("+=", "-="):
            env.pop(name, None)

    def _scan_body(self, tokens, env, visiting, report, *, loop_depth=0,
                   switch_depth=0, catchable=False):
        body = list(tokens)
        if body and body[-1] == ";":
            body.pop()
        if not body:
            return False
        if body[0] == "{":
            closing = _match_token(body, 0, "{", "}")
            return self._scan_tokens(body[1:closing], env, visiting, report,
                                     loop_depth=loop_depth, switch_depth=switch_depth,
                                     catchable=catchable)
        return self._scan_statement(body, env, visiting, report,
                                    loop_depth=loop_depth, switch_depth=switch_depth,
                                    catchable=catchable)

    def _scan_catch_part(self, tokens, env, visiting, report, loop_depth,
                         switch_depth, catchable):
        brace = next((index for index, token in enumerate(tokens)
                      if token == "{"), None)
        if brace is None:
            return False
        header = tokens[1:brace]
        escaped = False
        when = next((index for index, token in enumerate(header)
                     if token == "when"), None)
        if when is not None and when + 1 < len(header) and header[when + 1] == "(":
            closing = _match_token(header, when + 1)
            escaped |= self._scan_expression(header[when + 2:closing], env, visiting,
                                             report, catchable)
        closing = _match_token(tokens, brace, "{", "}")
        escaped |= self._scan_tokens(tokens[brace + 1:closing], env, visiting, report,
                                     loop_depth=loop_depth, switch_depth=switch_depth,
                                     catchable=catchable)
        return escaped

    def _scan_try_group(self, parts, index, env, visiting, report, loop_depth,
                        switch_depth, catchable):
        group = [parts[index]]
        cursor = index + 1
        while cursor < len(parts) and parts[cursor] and \
                parts[cursor][0] in ("catch", "finally"):
            group.append(parts[cursor])
            cursor += 1
        has_catch = any(part and part[0] == "catch" for part in group[1:])
        escaped = False
        try_part = group[0]
        brace = next((position for position, token in enumerate(try_part)
                      if token == "{"), None)
        if brace is not None:
            closing = _match_token(try_part, brace, "{", "}")
            escaped |= self._scan_tokens(
                try_part[brace + 1:closing], env, visiting, report,
                loop_depth=loop_depth, switch_depth=switch_depth,
                catchable=catchable or has_catch)
        for part in group[1:]:
            if not part:
                continue
            if part[0] == "catch":
                escaped |= self._scan_catch_part(part, env, visiting, report,
                                                 loop_depth, switch_depth, catchable)
            elif part[0] == "finally":
                brace = next((position for position, token in enumerate(part)
                              if token == "{"), None)
                if brace is not None:
                    closing = _match_token(part, brace, "{", "}")
                    escaped |= self._scan_tokens(
                        part[brace + 1:closing], env, visiting, report,
                        loop_depth=loop_depth, switch_depth=switch_depth,
                        catchable=catchable)
        return escaped, cursor

    def _scan_if_branch(self, condition, body, env, visiting, report, loop_depth,
                        switch_depth, catchable, reachable):
        if not reachable:
            return False
        value = _constant_condition(" ".join(condition))
        if report and not self._exit_only and value is False:
            self._report("constant-false control", "if (" + " ".join(condition) + ")")
        if value is False:
            return False
        escaped = self._scan_expression(condition, env, visiting, report, catchable)
        escaped |= self._scan_body(body, env, visiting, report,
                                   loop_depth=loop_depth, switch_depth=switch_depth,
                                   catchable=catchable)
        return escaped

    def _scan_if_group(self, parts, index, env, visiting, report, loop_depth,
                       switch_depth, catchable):
        group = [parts[index]]
        cursor = index + 1
        while cursor < len(parts) and parts[cursor] and parts[cursor][0] == "else":
            group.append(parts[cursor])
            cursor += 1
        escaped = False
        reachable = True
        for position, part in enumerate(group):
            tokens = list(part)
            if position > 0:
                tokens = tokens[1:]
            is_if = bool(tokens) and tokens[0] == "if"
            if is_if and len(tokens) > 2 and tokens[1] == "(":
                closing = _match_token(tokens, 1)
                condition = tokens[2:closing]
                tail = tokens[closing + 1:]
                value = _constant_condition(" ".join(condition))
                if report and not self._exit_only and value is False:
                    self._report("constant-false control",
                                 "if (" + " ".join(condition) + ")")
                if reachable and value is not False:
                    escaped |= self._scan_expression(condition, env, visiting,
                                                     report, catchable)
                    if tail and tail[0] == "{":
                        closing_body = _match_token(tail, 0, "{", "}")
                        escaped |= self._scan_tokens(
                            tail[1:closing_body], env, visiting, report,
                            loop_depth=loop_depth, switch_depth=switch_depth,
                            catchable=catchable)
                    else:
                        escaped |= self._scan_statement(
                            tail, env, visiting, report,
                            loop_depth=loop_depth, switch_depth=switch_depth,
                            catchable=catchable)
                if value is True:
                    reachable = False
            elif reachable:
                escaped |= self._scan_body(tokens, env, visiting, report,
                                           loop_depth=loop_depth, switch_depth=switch_depth,
                                           catchable=catchable)
                reachable = False
        return escaped, cursor

    def _scan_statement(self, tokens, env, visiting, report, *, loop_depth=0,
                        switch_depth=0, catchable=False):
        statement = list(tokens)
        if statement and statement[-1] == ";":
            statement.pop()
        if not statement:
            return False
        if statement[0] == "{":
            closing = _match_token(statement, 0, "{", "}")
            return self._scan_tokens(statement[1:closing], env, visiting, report,
                                     loop_depth=loop_depth, switch_depth=switch_depth,
                                     catchable=catchable)
        if statement[0] == "catch":
            return self._scan_catch_part(statement, env, visiting, report,
                                         loop_depth, switch_depth, catchable)
        if statement[0] == "finally":
            brace = next((position for position, token in enumerate(statement)
                          if token == "{"), None)
            if brace is not None:
                closing = _match_token(statement, brace, "{", "}")
                return self._scan_tokens(statement[brace + 1:closing], env, visiting,
                                         report, loop_depth=loop_depth,
                                         switch_depth=switch_depth, catchable=catchable)
            return False
        if statement[0] in ("case", "default"):
            colon = _find_top_level_token(statement, ":")
            if colon is not None:
                return self._scan_statement(statement[colon + 1:], env, visiting,
                                            report, loop_depth=loop_depth,
                                            switch_depth=switch_depth, catchable=catchable)
        if statement[0] == "else":
            return self._scan_body(statement[1:], env, visiting, report,
                                   loop_depth=loop_depth, switch_depth=switch_depth,
                                   catchable=catchable)
        if statement[0] == "if" and len(statement) > 2 and statement[1] == "(":
            escaped, _ = self._scan_if_group([statement], 0, env, visiting, report,
                                             loop_depth, switch_depth, catchable)
            return escaped
        if statement[0] == "switch" and len(statement) > 2 and statement[1] == "(":
            closing = _match_token(statement, 1)
            escaped = self._scan_expression(statement[2:closing], env, visiting,
                                            report, catchable)
            tail = statement[closing + 1:]
            if tail and tail[0] == "{":
                end = _match_token(tail, 0, "{", "}")
                escaped |= self._scan_tokens(tail[1:end], env, visiting, report,
                                             loop_depth=loop_depth,
                                             switch_depth=switch_depth + 1,
                                             catchable=catchable)
            return escaped
        if statement[0] in ("for", "foreach", "while") and len(statement) > 2 and \
                statement[1] == "(":
            closing = _match_token(statement, 1)
            header = statement[2:closing]
            tail = statement[closing + 1:]
            escaped = False
            skip_body = False
            if statement[0] == "for":
                clauses = _split_top_level(header, ";")
                if clauses and clauses[0]:
                    self._scan_assignment(clauses[0], env, visiting, report, catchable)
                    escaped |= self._scan_expression(clauses[0], env, visiting, report, catchable)
                if len(clauses) >= 2:
                    condition = clauses[1]
                    if report and not self._exit_only and (
                            _constant_condition(" ".join(condition)) is False or
                            _proven_zero_iteration_loop(" ".join(header))):
                        self._report("constant-false control",
                                     "for (" + " ".join(header) + ")")
                    escaped |= self._scan_expression(condition, env, visiting, report, catchable)
                    if _constant_condition(" ".join(condition)) is False or \
                            _proven_zero_iteration_loop(" ".join(header)):
                        skip_body = True
                if len(clauses) >= 3:
                    escaped |= self._scan_expression(clauses[2], env, visiting, report, catchable)
            elif statement[0] == "foreach":
                in_index = _find_top_level_token(header, "in")
                if in_index is not None:
                    source = header[in_index + 1:]
                    escaped |= self._scan_expression(
                        source, env, visiting, report, catchable)
                    source_binding = _binding_from_expression(
                        source, env, visiting)
                    left = header[:in_index]
                    deconstruction = _deconstruction_targets(left)
                    bindings = {}
                    if deconstruction is not None:
                        items = source_binding.get("items", []) \
                            if source_binding and source_binding.get("kind") == "container" \
                            else []
                        for position, names in enumerate(deconstruction):
                            item = items[position] if position < len(items) else None
                            subitems = item.get("items", []) \
                                if item and item.get("kind") == "container" else [item]
                            for subposition, name in enumerate(names):
                                bindings[name] = subitems[subposition] \
                                    if subposition < len(subitems) else None
                    else:
                        identifiers = [
                            token for token in left
                            if _is_identifier_token(token) and token not in ("var", "ref", "out")
                        ]
                        if identifiers:
                            if source_binding and source_binding.get("kind") == "container":
                                binding = _group_binding(source_binding.get("items", []))
                            else:
                                binding = source_binding
                            bindings[identifiers[-1]] = binding
                    previous = {
                        name: (name in env, env.get(name)) for name in bindings
                    }
                    for name, binding in bindings.items():
                        if binding:
                            env[name] = binding
                        else:
                            env.pop(name, None)
                    try:
                        if not skip_body:
                            escaped |= self._scan_body(
                                tail, env, visiting, report,
                                loop_depth=loop_depth + 1,
                                switch_depth=switch_depth, catchable=catchable)
                    finally:
                        for name, (was_present, old_binding) in previous.items():
                            if was_present:
                                env[name] = old_binding
                            else:
                                env.pop(name, None)
                    return escaped
            else:
                escaped |= self._scan_expression(header, env, visiting, report, catchable)
                if _constant_condition(" ".join(header)) is False:
                    if report and not self._exit_only:
                        self._report("constant-false control",
                                     "while (" + " ".join(header) + ")")
                    skip_body = True
            if not skip_body:
                escaped |= self._scan_body(tail, env, visiting, report,
                                           loop_depth=loop_depth + 1,
                                           switch_depth=switch_depth, catchable=catchable)
            return escaped
        if statement[0] == "do":
            escaped = self._scan_body(statement[1:], env, visiting, report,
                                      loop_depth=loop_depth + 1,
                                      switch_depth=switch_depth, catchable=catchable)
            tail_condition = next((index for index, token in enumerate(statement)
                                   if token == "while"), None)
            if tail_condition is not None and tail_condition + 1 < len(statement) and \
                    statement[tail_condition + 1] == "(":
                closing = _match_token(statement, tail_condition + 1)
                escaped |= self._scan_expression(statement[tail_condition + 2:closing],
                                                 env, visiting, report, catchable)
            return escaped
        if statement[0] in ("try", "finally", "checked", "unchecked", "unsafe"):
            escaped = False
            index = 1
            while index < len(statement):
                if statement[index] == "{":
                    closing = _match_token(statement, index, "{", "}")
                    escaped |= self._scan_tokens(
                        statement[index + 1:closing], env, visiting, report,
                        loop_depth=loop_depth, switch_depth=switch_depth,
                        catchable=catchable)
                    index = closing + 1
                else:
                    index += 1
            return escaped
        if statement[0] in ("using", "lock", "fixed"):
            index = 1
            escaped = False
            if statement[0] == "using" and len(statement) > 1 and \
                    statement[1] in ("var", "static", "(") and statement[1] != "(":
                if statement[1] == "static":
                    return False
                assigned = self._scan_assignment(statement[1:], env, visiting, report, catchable)
                return bool(assigned)
            if index < len(statement) and statement[index] == "(":
                closing = _match_token(statement, index)
                header = statement[index + 1:closing]
                self._scan_assignment(header, env, visiting, report, catchable)
                escaped |= self._scan_expression(header, env, visiting, report, catchable)
                index = closing + 1
            elif statement[0] == "using":
                assigned = self._scan_assignment(statement[1:], env, visiting, report, catchable)
                return bool(assigned)
            if index < len(statement):
                escaped |= self._scan_body(statement[index:], env, visiting, report,
                                           loop_depth=loop_depth, switch_depth=switch_depth,
                                           catchable=catchable)
            return escaped
        if statement[0] == "await" and len(statement) > 1 and statement[1] == "using":
            return self._scan_statement(statement[1:], env, visiting, report,
                                        loop_depth=loop_depth, switch_depth=switch_depth,
                                        catchable=catchable)
        if _parse_local_function_tokens(statement, env) is not None:
            return False
        if statement[0] == "return":
            if self._exit_only:
                return self._scan_expression(statement[1:], env, visiting, False, catchable)
            escaped = self._scan_expression(statement[1:], env, visiting, report, catchable)
            if report:
                self._report("early exit", "return")
            return escaped
        if statement[0] == "yield":
            expression_start = 2 if len(statement) > 1 and statement[1] == "return" else 1
            return self._scan_expression(statement[expression_start:], env, visiting,
                                         report, catchable)
        if statement[0] in ("break", "continue"):
            if not self._exit_only and report:
                allowed = statement[0] == "break" and \
                    (loop_depth > 0 or switch_depth > 0) or \
                    statement[0] == "continue" and loop_depth > 0
                if not allowed:
                    self._report("early exit", statement[0])
            return False
        if statement[0] == "goto":
            if not self._exit_only and report:
                self._report("early exit", "goto")
            return not self._exit_only
        if statement[0] == "throw":
            if report and not self._exit_only and statement[1:2] != [";"]:
                pass
            if self._exit_only or catchable:
                return False
            return True
        assigned = self._scan_assignment(statement, env, visiting, report, catchable)
        if assigned is not None:
            return assigned
        return self._scan_expression(statement, env, visiting, report, catchable)

    def _scan_tokens(self, tokens, env, visiting, report, *, loop_depth=0,
                     switch_depth=0, catchable=False):
        parts = _top_level_statements(tokens)
        for statement in parts:
            _parse_local_function_tokens(statement, env)
        escaped = False
        index = 0
        while index < len(parts):
            part = parts[index]
            if not part:
                index += 1
                continue
            if part[0] == "try":
                result, index = self._scan_try_group(
                    parts, index, env, visiting, report, loop_depth, switch_depth, catchable)
                escaped |= result
                continue
            if part[0] == "if":
                result, index = self._scan_if_group(
                    parts, index, env, visiting, report, loop_depth, switch_depth, catchable)
                escaped |= result
                continue
            escaped |= self._scan_statement(part, env, visiting, report,
                                            loop_depth=loop_depth, switch_depth=switch_depth,
                                            catchable=catchable)
            index += 1
        return escaped


def _deconstruction_targets(tokens):
    if not tokens:
        return None
    inner = list(tokens)
    if inner[0] == "var" and len(inner) > 1 and inner[1] == "(":
        inner = inner[1:]
    if not (inner[0] == "(" and _match_token(inner, 0) == len(inner) - 1):
        if _find_top_level_token(tokens, ",") is None:
            return None
        inner = tokens
    else:
        inner = inner[1:-1]
    elements = _split_top_level(inner, ",")
    if len(elements) < 2:
        return None
    targets = []
    for element in elements:
        nested = _deconstruction_targets(element)
        if nested is not None:
            targets.append([name for group in nested for name in group])
            continue
        identifiers = [token for token in element
                       if _is_identifier_token(token) and token not in ("var", "out", "ref")]
        if not identifiers:
            return None
        targets.append([identifiers[-1]])
    return targets


def _deconstruction_values(tokens):
    values = list(tokens)
    if values and values[-1] == ";":
        values.pop()
    if values and values[0] == "(" and _match_token(values, 0) == len(values) - 1:
        values = values[1:-1]
    if _find_top_level_token(values, ",") is None:
        return [values]
    return _split_top_level(values, ",")


def _is_unconditional_termination(statement):
    return _TERMINATOR.match(statement.strip()) is not None


def _reachable_flow(code):
    """Flatten reachable blocks and stop once an unconditional exit is reached."""
    result, outcome = _flow_outcome(statements(code))
    return result, outcome != "complete"


def _if_statement_parts(statement):
    match = re.match(r"^if\s*\(", statement)
    if not match:
        return None
    opening = statement.find("(", match.start())
    closing = _matching_paren(statement, opening)
    condition = statement[opening + 1:closing]
    tail = statement[closing + 1:].strip()
    if tail.startswith("{"):
        body = _balanced_block(tail)
    else:
        body_parts = statements(tail)
        body = body_parts[0] if body_parts else ""
    return condition, body


def _combine_outcomes(outcomes):
    if not outcomes:
        return "complete"
    if all(outcome == "complete" for outcome in outcomes):
        return "complete"
    if any(outcome == "hard" for outcome in outcomes):
        return "hard"
    if all(outcome == "throw" for outcome in outcomes):
        return "throw"
    return "complete"


def _if_group_branch(branch):
    candidate = branch.strip()
    if candidate.startswith("else"):
        candidate = candidate[4:].strip()
        if candidate.startswith("if"):
            return _if_statement_parts(candidate)
        if candidate.startswith("{"):
            return None, _balanced_block(candidate)
        branch_parts = statements(candidate)
        return None, branch_parts[0] if branch_parts else ""
    return _if_statement_parts(candidate)


def _flow_outcome(parts):
    result = []
    index = 0
    while index < len(parts):
        raw = parts[index]
        statement = _mask_callable_bodies(raw.strip())
        if not statement:
            index += 1
            continue
        if re.match(r"^(?:catch|finally)\b", statement):
            index += 1
            continue
        if (match := re.match(r"^if\s*\(", statement)):
            group = [statement]
            cursor = index + 1
            while cursor < len(parts) and parts[cursor].strip().startswith("else"):
                group.append(_mask_callable_bodies(parts[cursor].strip()))
                cursor += 1
            parsed = [_if_group_branch(branch) for branch in group]
            first = parsed[0]
            if first is not None:
                value = _constant_condition(first[0])
                if value is True:
                    nested_result, outcome = _flow_outcome(statements(first[1]))
                    result.extend(nested_result)
                    if outcome != "complete":
                        return result, outcome
                    index = cursor
                    continue
                if value is False:
                    for condition, body in parsed[1:]:
                        branch_value = None if condition is None else \
                            _constant_condition(condition)
                        if branch_value is False:
                            continue
                        if branch_value is True:
                            nested_result, outcome = _flow_outcome(statements(body))
                            result.extend(nested_result)
                            if outcome != "complete":
                                return result, outcome
                            break
                        if condition is None:
                            nested_result, outcome = _flow_outcome(statements(body))
                            result.extend(nested_result)
                            if outcome != "complete":
                                return result, outcome
                            break
                        _, outcome = _flow_outcome(statements(body))
                        if outcome == "hard":
                            return result, outcome
                        break
                else:
                    branch_outcomes = []
                    has_unconditional_else = False
                    for condition, body in parsed:
                        branch_value = None if condition is None else \
                            _constant_condition(condition)
                        if branch_value is False:
                            continue
                        if condition is None:
                            has_unconditional_else = True
                        _, outcome = _flow_outcome(statements(body))
                        branch_outcomes.append(outcome)
                        if branch_value is True:
                            has_unconditional_else = True
                            break
                    if not has_unconditional_else:
                        branch_outcomes.append("complete")
                    combined = _combine_outcomes(branch_outcomes)
                    if combined != "complete":
                        return result, combined
            index = cursor
            continue
        if statement.startswith("{"):
            nested_result, outcome = _flow_outcome(statements(_balanced_block(statement)))
            result.extend(nested_result)
            if outcome != "complete":
                return result, outcome
            index += 1
            continue
        if re.match(r"^try\b", statement):
            group = [statement]
            cursor = index + 1
            while cursor < len(parts) and re.match(
                    r"^(?:catch|finally)\b", _mask_callable_bodies(parts[cursor].strip())):
                group.append(_mask_callable_bodies(parts[cursor].strip()))
                cursor += 1
            try_statement = group[0]
            if "{" not in try_statement:
                index = cursor
                continue
            try_result, try_outcome = _flow_outcome(
                statements(_balanced_block(try_statement)))
            catches = [item for item in group[1:] if item.startswith("catch")]
            finalizers = [item for item in group[1:] if item.startswith("finally")]
            outcome = try_outcome
            if try_outcome == "throw" and catches:
                catch_outcomes = []
                for catch in catches:
                    if "{" not in catch:
                        continue
                    _, catch_outcome = _flow_outcome(statements(_balanced_block(catch)))
                    catch_outcomes.append(catch_outcome)
                outcome = _combine_outcomes(catch_outcomes) if catch_outcomes else "throw"
                for item in try_result:
                    if not _is_unconditional_termination(item):
                        result.append(item)
            else:
                result.extend(try_result)
            for finalizer in finalizers:
                if "{" not in finalizer:
                    continue
                _, finally_outcome = _flow_outcome(statements(_balanced_block(finalizer)))
                if finally_outcome != "complete":
                    outcome = finally_outcome
            if outcome != "complete":
                return result, outcome
            index = cursor
            continue
        if _CONTROL_FLOW.match(statement):
            index += 1
            continue
        if re.match(
            r"^(?:using\s*\(|lock\s*\(|checked\s*\{|unchecked\s*\{|"
            r"unsafe\s*\{)",
            statement,
        ):
            nested_result, outcome = _flow_outcome(statements(_balanced_block(statement)))
            result.extend(nested_result)
            if outcome != "complete":
                return result, outcome
            index += 1
            continue
        result.append(statement)
        if _is_unconditional_termination(statement):
            return result, "throw" if statement.startswith("throw") else "hard"
        index += 1
    return result, "complete"


def _guaranteed_statements(code):
    return _reachable_flow(code)[0]


def _constant_condition(condition):
    """Evaluate literal-only C# boolean conditions without accepting runtime code."""
    text = condition.strip()
    if not text:
        return None
    text = text.replace("&&", " and ").replace("||", " or ")
    text = re.sub(r"!(?!=)", " not ", text)
    text = re.sub(r"\btrue\b", "True", text)
    text = re.sub(r"\bfalse\b", "False", text)
    text = re.sub(r"\b(\d[\d_]*)[uUlL]+\b", r"\1", text)
    text = text.strip()
    try:
        node = ast.parse(text, mode="eval").body
    except (SyntaxError, ValueError):
        return None

    def value(item):
        if isinstance(item, ast.Constant):
            if isinstance(item.value, bool):
                return item.value
            if isinstance(item.value, int):
                return item.value
            return None
        if isinstance(item, ast.UnaryOp) and isinstance(item.op, ast.Not):
            inner = value(item.operand)
            return None if not isinstance(inner, bool) else not inner
        if isinstance(item, ast.UnaryOp) and isinstance(item.op, (ast.USub, ast.UAdd)):
            inner = value(item.operand)
            if isinstance(inner, bool) or not isinstance(inner, int):
                return None
            return -inner if isinstance(item.op, ast.USub) else inner
        if isinstance(item, ast.BoolOp):
            values = [value(part) for part in item.values]
            if any(part is not None and not isinstance(part, bool) for part in values):
                return None
            if isinstance(item.op, ast.And):
                if any(part is False for part in values):
                    return False
                return True if all(part is True for part in values) else None
            if isinstance(item.op, ast.Or):
                if any(part is True for part in values):
                    return True
                return False if all(part is False for part in values) else None
        if isinstance(item, ast.Compare):
            current = value(item.left)
            if current is None:
                return None
            for operator, comparator in zip(item.ops, item.comparators):
                right = value(comparator)
                if right is None:
                    return None
                if isinstance(current, bool) != isinstance(right, bool):
                    return None
                if isinstance(operator, ast.Eq):
                    matched = current == right
                elif isinstance(operator, ast.NotEq):
                    matched = current != right
                elif isinstance(operator, ast.Lt):
                    matched = current < right
                elif isinstance(operator, ast.LtE):
                    matched = current <= right
                elif isinstance(operator, ast.Gt):
                    matched = current > right
                elif isinstance(operator, ast.GtE):
                    matched = current >= right
                else:
                    return None
                if not matched:
                    return False
                current = right
            return True
        return None

    result = value(node)
    return result if isinstance(result, bool) else None


def _literal_integer(text):
    match = re.fullmatch(r"([+-]?)\s*(\d[\d_]*)", text.strip())
    if not match:
        return None
    sign = -1 if match.group(1) == "-" else 1
    return sign * int(match.group(2).replace("_", ""))


def _proven_zero_iteration_loop(inner):
    """Prove a for loop is skipped from its literal initializer and guard."""
    clauses = statements(inner, ";")
    if len(clauses) < 3:
        return False
    initializer = clauses[0].strip()
    if initializer.endswith(";"):
        initializer = initializer[:-1].strip()
    condition = clauses[1].strip()
    if condition.endswith(";"):
        condition = condition[:-1].strip()
    match = re.fullmatch(
        r"(?:(?:var|int|long|bool)\s+)?([A-Za-z_]\w*)\s*=\s*(.+)",
        initializer,
    )
    if not match:
        return False
    name, initial = match.group(1), match.group(2).strip()
    number = _literal_integer(initial)
    if number is not None:
        replacement = str(number)
    elif initial in ("true", "false"):
        replacement = initial.capitalize()
    else:
        return False
    substituted = re.sub(rf"\b{re.escape(name)}\b", replacement, condition)
    return _constant_condition(substituted) is False


def _matching_paren(code, opening):
    depth = 0
    for index in range(opening, len(code)):
        if code[index] == "(":
            depth += 1
        elif code[index] == ")":
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError("Unbalanced C# condition")


def _constant_false_controls(code):
    findings = []
    for match in re.finditer(r"\b(if|while|for)\s*\(", code):
        opening = match.end() - 1
        inner = code[opening + 1:_matching_paren(code, opening)]
        if match[1] == "for":
            clauses = statements(inner, ";")
            if len(clauses) < 3:
                continue
            condition = clauses[1].strip()
            if condition.endswith(";"):
                condition = condition[:-1].strip()
            if _constant_condition(condition) is False or _proven_zero_iteration_loop(inner):
                findings.append(f"for ({' '.join(inner.split())})")
            continue
        if _constant_condition(inner) is False:
            findings.append(f"{match[1]} ({' '.join(inner.split())})")
    return findings


def _flow_issues(code):
    return _ExecutableFlowAnalyzer().scan(code)


def _ordered_issues(code, required):
    issues = []
    offset = 0
    for fragment in required:
        position = code.find(fragment, offset)
        if position < 0:
            issues.append(f"missing or out of order: {fragment}")
            continue
        offset = position + len(fragment)
    return issues


def _task_run_body(statement):
    marker = "Task.Run(() =>"
    start = statement.find(marker)
    if start < 0:
        return None
    return _balanced_block(statement, start + len(marker))


def _windows_condition_kind(condition, aliases=None, static_imports=None):
    tokens = _csharp_tokens(" ".join(condition.split()))
    if not tokens:
        return None
    aliases = aliases or {}
    static_imports = set(static_imports or ())

    def tri_not(value):
        return None if value is None else not value

    def tri_and(left, right):
        if left is False or right is False:
            return False
        if left is True and right is True:
            return True
        return None

    def tri_xor(left, right):
        if left is None or right is None:
            return None
        return left != right

    def tri_or(left, right):
        if left is True or right is True:
            return True
        if left is False and right is False:
            return False
        return None

    def evaluate(os_value):
        position = 0

        def peek():
            return tokens[position] if position < len(tokens) else None

        def take(expected=None):
            nonlocal position
            if position >= len(tokens):
                raise ValueError
            token = tokens[position]
            if expected is not None and token != expected:
                raise ValueError
            position += 1
            return token

        def parse_ternary():
            condition_value = parse_or()
            if peek() != "?":
                return condition_value
            take("?")
            when_true = parse_ternary()
            take(":")
            when_false = parse_ternary()
            if condition_value is True:
                return when_true
            if condition_value is False:
                return when_false
            return when_true if when_true == when_false else None

        def parse_or():
            value = parse_conditional_and()
            while peek() == "||":
                take("||")
                value = tri_or(value, parse_conditional_and())
            return value

        def parse_conditional_and():
            value = parse_bit_or()
            while peek() == "&&":
                take("&&")
                value = tri_and(value, parse_bit_or())
            return value

        def parse_bit_or():
            value = parse_bit_xor()
            while peek() == "|":
                take("|")
                value = tri_or(value, parse_bit_xor())
            return value

        def parse_bit_xor():
            value = parse_bit_and()
            while peek() == "^":
                take("^")
                value = tri_xor(value, parse_bit_and())
            return value

        def parse_bit_and():
            value = parse_equality()
            while peek() == "&":
                take("&")
                value = tri_and(value, parse_equality())
            return value

        def parse_equality():
            value = parse_unary()
            while peek() in ("==", "!=", "is"):
                operator = take()
                if operator == "is":
                    negated = peek() == "not"
                    if negated:
                        take("not")
                    pattern = take()
                    if pattern not in ("true", "false"):
                        raise ValueError
                    right = not negated if pattern == "true" else negated
                else:
                    right = parse_unary()
                equal = None if value is None or right is None else value == right
                value = tri_not(equal) if operator == "!=" else equal
            return value

        def parse_unary():
            if peek() == "!":
                take("!")
                return tri_not(parse_unary())
            return parse_primary()

        def is_windows_atom():
            nonlocal position
            if tokens[position:position + 5] == \
                    ["OperatingSystem", ".", "IsWindows", "(", ")"]:
                position += 5
                return True
            if tokens[position:position + 7] == \
                    ["System", ".", "OperatingSystem", ".", "IsWindows", "(", ")"]:
                position += 7
                return True
            if tokens[position:position + 9] == \
                    ["global", "::", "System", ".", "OperatingSystem", ".", "IsWindows", "(", ")"]:
                position += 9
                return True
            if position < len(tokens) and _is_identifier_token(tokens[position]):
                cursor = position
                names = []
                while cursor < len(tokens) and _is_identifier_token(tokens[cursor]):
                    names.append(tokens[cursor])
                    cursor += 1
                    if cursor < len(tokens) and tokens[cursor] in (".", "::"):
                        cursor += 1
                        continue
                    break
                alias_env = {
                    alias: {"kind": "type-alias", "target": target}
                    for alias, target in aliases.items()
                }
                if names and names[-1] == "IsWindows" and \
                        tokens[cursor:cursor + 2] == ["(", ")"] and \
                        _expand_type_alias(names[:-1], alias_env) == \
                        ["System", "OperatingSystem"]:
                    position = cursor + 2
                    return True
            if "System.OperatingSystem" in static_imports and \
                    tokens[position:position + 3] == ["IsWindows", "(", ")"]:
                position += 3
                return True
            return False

        def parse_primary():
            nonlocal position
            token = peek()
            if token == "(":
                take("(")
                value = parse_ternary()
                take(")")
                return value
            if token in ("true", "false"):
                take()
                return token == "true"
            if is_windows_atom():
                return os_value
            raise ValueError

        result = parse_ternary()
        if position != len(tokens):
            raise ValueError
        return result

    try:
        on_windows = evaluate(True)
        off_windows = evaluate(False)
    except ValueError:
        return None
    if on_windows is True and off_windows is False:
        return "windows"
    if on_windows is False and off_windows is True:
        return "not-windows"
    return None


def _context_using_prefix(aliases, static_imports):
    prefix = []
    for alias, target in sorted((aliases or {}).items()):
        prefix.append(f"using {alias} = {target};")
    for target in sorted(static_imports or ()):
        prefix.append(f"using static {target};")
    return " ".join(prefix)


def _statement_fails_tokens(tokens, aliases=None, static_imports=None):
    if not tokens:
        return False
    text = " ".join(tokens)
    if tokens[0] == "{":
        text = " ".join(tokens[1:-1]) if _match_token(tokens, 0, "{", "}") == len(tokens) - 1 \
            else text
    flow = _guaranteed_statements(text)
    prefix = _context_using_prefix(aliases, static_imports)
    for item in flow:
        item_tokens = _csharp_tokens(item)
        if item_tokens and item_tokens[0] == "throw":
            return True
        issues = _ExecutableFlowAnalyzer().scan(prefix + " " + item)
        if any(issue.startswith("early exit: invoked Environment.") for issue in issues):
            return True
    return False


def _statement_throws(statement):
    return _statement_fails_tokens(_csharp_tokens(statement))


def _is_windows_fail_fast_guard(statement, aliases=None, static_imports=None):
    tokens = _csharp_tokens(statement.strip())
    if not tokens:
        return False
    if tokens[0] == "Expect" and len(tokens) > 1 and tokens[1] == "(":
        closing = _match_token(tokens, 1)
        args = _split_top_level(tokens[2:closing], ",") \
            if closing > 2 else []
        return len(args) == 2 and _windows_condition_kind(
            " ".join(args[0]), aliases, static_imports) == "windows"
    if tokens[0] != "if" or len(tokens) < 3 or tokens[1] != "(":
        return False
    closing = _match_token(tokens, 1)
    condition = tokens[2:closing]
    tail = tokens[closing + 1:]
    kind = _windows_condition_kind(" ".join(condition), aliases, static_imports)
    if kind == "not-windows":
        if _find_top_level_token(tail, "else") is not None:
            return False
        return _statement_fails_tokens(tail, aliases, static_imports)
    if kind == "windows":
        if not tail or tail[0] != "{":
            return False
        closing_block = _match_token(tail, 0, "{", "}")
        if tail[1:closing_block]:
            return False
        rest = tail[closing_block + 1:]
        if not rest or rest[0] != "else":
            return False
        return _statement_fails_tokens(rest[1:], aliases, static_imports)
    return False


def _statement_if_parts(statement):
    match = re.match(r"^if\s*\(", statement)
    if not match:
        return None
    opening = statement.find("(", match.start())
    closing = _matching_paren(statement, opening)
    condition = statement[opening + 1:closing]
    tail = statement[closing + 1:].strip()
    if tail.startswith("{"):
        body = _balanced_block(tail)
    else:
        parts = statements(tail)
        body = parts[0] if parts else ""
    return condition, body


def _termination_issues(tokens, aliases, static_imports, *, allow_windows_guard=False,
                        loop_depth=0, switch_depth=0, catchable=False, in_catch=False):
    parts = _top_level_statements(tokens)
    issues = []
    index = 0
    seen_executable = False
    while index < len(parts):
        part = parts[index]
        if not part:
            index += 1
            continue
        if part[0] == "using" and len(part) > 1 and part[1] != "var":
            index += 1
            continue
        if _parse_local_function_tokens(list(part), {}) is not None:
            index += 1
            continue
        if not seen_executable and allow_windows_guard:
            guard_parts = [part]
            cursor = index + 1
            while cursor < len(parts) and parts[cursor] and \
                    parts[cursor][0] == "else":
                guard_parts.append(parts[cursor])
                cursor += 1
            guard_text = " ".join(" ".join(item) for item in guard_parts)
            if _is_windows_fail_fast_guard(guard_text, aliases, static_imports):
                seen_executable = True
                index = cursor
                continue
        seen_executable = True
        if part[0] == "try":
            group = [part]
            cursor = index + 1
            while cursor < len(parts) and parts[cursor] and \
                    parts[cursor][0] in ("catch", "finally"):
                group.append(parts[cursor])
                cursor += 1
            has_catch = any(item and item[0] == "catch" for item in group[1:])
            try_part = group[0]
            brace = next((position for position, token in enumerate(try_part)
                          if token == "{"), None)
            if brace is not None:
                closing = _match_token(try_part, brace, "{", "}")
                issues.extend(_termination_issues(
                    try_part[brace + 1:closing], aliases, static_imports,
                    loop_depth=loop_depth, switch_depth=switch_depth,
                    catchable=catchable or has_catch, in_catch=False))
            for item in group[1:]:
                if not item:
                    continue
                if item[0] == "catch":
                    brace = next((position for position, token in enumerate(item)
                                  if token == "{"), None)
                    if brace is not None:
                        closing = _match_token(item, brace, "{", "}")
                        issues.extend(_termination_issues(
                            item[brace + 1:closing], aliases, static_imports,
                            loop_depth=loop_depth, switch_depth=switch_depth,
                            catchable=catchable, in_catch=True))
                elif item[0] == "finally":
                    brace = next((position for position, token in enumerate(item)
                                  if token == "{"), None)
                    if brace is not None:
                        closing = _match_token(item, brace, "{", "}")
                        issues.extend(_termination_issues(
                            item[brace + 1:closing], aliases, static_imports,
                            loop_depth=loop_depth, switch_depth=switch_depth,
                            catchable=catchable, in_catch=in_catch))
            index = cursor
            continue
        if part[0] == "if":
            group = [part]
            cursor = index + 1
            while cursor < len(parts) and parts[cursor] and parts[cursor][0] == "else":
                group.append(parts[cursor])
                cursor += 1
            reachable = True
            for position, branch in enumerate(group):
                tokens_branch = list(branch)
                if position > 0:
                    tokens_branch = tokens_branch[1:]
                if tokens_branch and tokens_branch[0] == "if" and len(tokens_branch) > 2 and \
                        tokens_branch[1] == "(":
                    closing = _match_token(tokens_branch, 1)
                    value = _constant_condition(" ".join(tokens_branch[2:closing]))
                    if reachable and value is not False:
                        body = tokens_branch[closing + 1:]
                        issues.extend(_termination_issues(
                            body, aliases, static_imports,
                            loop_depth=loop_depth, switch_depth=switch_depth,
                            catchable=catchable, in_catch=in_catch))
                    if value is True:
                        reachable = False
                elif reachable:
                    issues.extend(_termination_issues(
                        tokens_branch, aliases, static_imports,
                        loop_depth=loop_depth, switch_depth=switch_depth,
                        catchable=catchable, in_catch=in_catch))
                    reachable = False
            index = cursor
            continue
        if part[0] in ("for", "foreach", "while") and len(part) > 2 and part[1] == "(":
            closing = _match_token(part, 1)
            header = part[2:closing]
            body = part[closing + 1:]
            skip_body = False
            if part[0] == "for":
                clauses = _split_top_level(header, ";")
                if len(clauses) >= 2 and (
                        _constant_condition(" ".join(clauses[1])) is False or
                        _proven_zero_iteration_loop(" ".join(header))):
                    skip_body = True
            elif part[0] == "while":
                if _constant_condition(" ".join(header)) is False:
                    skip_body = True
            if not skip_body:
                issues.extend(_termination_issues(
                    body, aliases, static_imports,
                    loop_depth=loop_depth + 1, switch_depth=switch_depth,
                    catchable=catchable, in_catch=in_catch))
            index += 1
            continue
        if part[0] == "do":
            issues.extend(_termination_issues(
                part[1:], aliases, static_imports,
                loop_depth=loop_depth + 1, switch_depth=switch_depth,
                catchable=catchable, in_catch=in_catch))
            index += 1
            continue
        if part[0] == "switch":
            brace = next((position for position, token in enumerate(part)
                          if token == "{"), None)
            if brace is not None:
                closing = _match_token(part, brace, "{", "}")
                issues.extend(_termination_issues(
                    part[brace + 1:closing], aliases, static_imports,
                    loop_depth=loop_depth, switch_depth=switch_depth + 1,
                    catchable=catchable, in_catch=in_catch))
            index += 1
            continue
        if part[0] in ("case", "default"):
            colon = _find_top_level_token(part, ":")
            if colon is not None:
                issues.extend(_termination_issues(
                    part[colon + 1:], aliases, static_imports,
                    loop_depth=loop_depth, switch_depth=switch_depth,
                    catchable=catchable, in_catch=in_catch))
            index += 1
            continue
        if part[0] == "else":
            issues.extend(_termination_issues(
                part[1:], aliases, static_imports,
                loop_depth=loop_depth, switch_depth=switch_depth,
                catchable=catchable, in_catch=in_catch))
            index += 1
            continue
        if part[0] in ("finally", "checked", "unchecked", "unsafe", "{") or (
                part[0] in ("using", "lock", "fixed") and
                any(token == "{" for token in part)):
            brace = next((position for position, token in enumerate(part)
                          if token == "{"), None)
            if brace is not None:
                closing = _match_token(part, brace, "{", "}")
                issues.extend(_termination_issues(
                    part[brace + 1:closing], aliases, static_imports,
                    loop_depth=loop_depth, switch_depth=switch_depth,
                    catchable=catchable, in_catch=in_catch))
            index += 1
            continue
        if part[0] in ("return", "goto"):
            issues.append(f"unapproved early termination: {part[0]}")
        elif part[0] in ("break", "continue"):
            allowed = part[0] == "break" and (loop_depth > 0 or switch_depth > 0) or \
                part[0] == "continue" and loop_depth > 0
            if not allowed:
                issues.append(f"unapproved early termination: {part[0]}")
        elif part[0] == "throw":
            if not catchable and not in_catch:
                issues.append("unapproved early termination: throw")
        else:
            issues.extend(_termination_expression_exits(part, aliases, static_imports))
        index += 1
    return issues


def _termination_expression_exits(tokens, aliases, static_imports):
    env = {}
    for alias, target in (aliases or {}).items():
        env[alias] = {"kind": "type-alias", "target": target}
    if "System.Environment" in set(static_imports or ()):
        env["Exit"] = {"kind": "exit", "name": "Environment.Exit"}
        env["FailFast"] = {"kind": "exit", "name": "Environment.FailFast"}
    issues = []
    switch_ranges = _switch_expression_ranges(tokens)
    callable_ranges = _callable_literal_ranges(tokens, switch_ranges)
    for index, token in enumerate(tokens):
        if token != "(" or index == 0 or _inside_ranges(index, callable_ranges):
            continue
        callee = _callee_tokens(tokens, index)
        if not callee:
            continue
        binding = _environment_binding(callee, env)
        if binding:
            issues.append(f"unapproved early termination: {binding['name']}")
    return issues


def _sequence_termination_issues(code, *, allow_windows_guard=False):
    tokens = _csharp_tokens(code)
    _, _, aliases, static_imports = _using_context(list(tokens))
    return _termination_issues(tokens, aliases, static_imports,
                               allow_windows_guard=allow_windows_guard)


def _throw_before_call(code, call):
    for statement in statements(code):
        if call in statement:
            return [] if statement == call else [
                "CheckReparsePoints must be called as a standalone statement"]
    return []


def paths_flow_issues(code):
    issues = _flow_issues(code)
    issues.extend(_sequence_termination_issues(code))
    call = "CheckReparsePoints();"
    if code.count(call) != 1:
        issues.append("CheckReparsePoints must be called exactly once")
    flow = _guaranteed_statements(code)
    if not flow or flow[-1] != call:
        issues.append("CheckReparsePoints must be the last unconditionally reachable step")
    if any(_is_unconditional_termination(item) for item in flow[:-1]):
        issues.append("CheckReparsePoints must not follow unconditional termination")
    issues.extend(_throw_before_call(code, call))
    return issues


def reparse_flow_issues(original, masked):
    issues = _flow_issues(masked)
    issues.extend(_sequence_termination_issues(masked, allow_windows_guard=True))
    if "SKIP" in original:
        issues.append("reparse checks must fail instead of reporting SKIP")
    top_level = statements(masked)
    tokens = _csharp_tokens(masked)
    _, _, aliases, static_imports = _using_context(list(tokens))
    guard = None
    for index, item in enumerate(top_level):
        if re.match(r"^using\s+(?!var\b|\()", item):
            continue
        guard = item
        if item.startswith("if"):
            cursor = index + 1
            while cursor < len(top_level) and top_level[cursor].startswith("else"):
                guard += " " + top_level[cursor]
                cursor += 1
        break
    if not guard or not _is_windows_fail_fast_guard(guard, aliases, static_imports):
        issues.append("non-Windows hosts must fail before the link test")
    flow = _guaranteed_statements(masked)
    using = "using var temp = new TempDirectory();"
    if using not in flow:
        issues.append("reparse checks must create the temp directory unconditionally")
    else:
        after = " ".join(flow[flow.index(using) + 1:])
        issues.extend(_ordered_issues(after, (
            "Directory.CreateSymbolicLink(candidateLink, target);",
            "Directory.CreateSymbolicLink(rootLink, root);",
            "Expect((File.GetAttributes(candidateLink) & FileAttributes.ReparsePoint) != 0",
            "var scanned = registry.Scan();",
            "linked.Failure ==",
            "var fallback = reader.Check(Id, [",
            "ReferenceEquals(fallback.Enabled, previous)",
            "var linkedRoot = new ExtensionPackageReader(rootLink, validator).Discover();",
            "linkedRoot.Failure ==",
            "linkedRoot.Candidates.IsEmpty",
        )))
    return issues


def concurrency_flow_issues(masked):
    issues = _flow_issues(masked)
    issues.extend(_sequence_termination_issues(masked))
    top_level = statements(masked)
    using = "using var temp = new TempDirectory();"
    if not top_level or top_level[0] != using:
        issues.append("concurrency checks must create the temp directory first")
    if any(re.match(r"^(?:if|else|switch|while|for|do)\b", item) for item in top_level):
        issues.append("concurrency checks must not gate their body behind top-level control flow")

    flow = _guaranteed_statements(masked)
    after = " ".join(flow[flow.index(using) + 1:]) if using in flow else ""
    issues.extend(_ordered_issues(after, (
        "var observations = new ConcurrentBag<(",
        "using var start = new ManualResetEventSlim(false);",
        "Enumerable.Range(0, 4).Select(_ =>",
        "start.Set();",
        "Task.WaitAll(readers.Append(writer).ToArray());",
        "var final = registry.Snapshot;",
        "Expect(!ReferenceEquals(initialSnapshot, finalSnapshot)",
        "Expect(observations.Count == 4 * 200",
        "ReferenceEquals(initial.Find(Id), initialSnapshot)",
    )))

    observation_loop = next((item for item in top_level
                             if item.startswith("foreach (var observation in observations) {")), None)
    if observation_loop is None:
        issues.append("concurrent observation assertions must remain in a top-level loop")
    else:
        loop_flow = " ".join(_guaranteed_statements(_balanced_block(observation_loop)))
        if "ReferenceEquals(observation.Snapshot.Find(Id), observation.Enabled)" not in loop_flow:
            issues.append("concurrent observation assertions must stay unconditionally inside their loop")

    readers = next((item for item in top_level if item.startswith(
        "var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>")), None)
    writer = next((item for item in top_level if item.startswith("var writer = Task.Run(() =>")), None)
    if readers is None or writer is None:
        issues.append("concurrent reader and writer tasks must remain top-level")
    else:
        reader_body = _task_run_body(readers)
        reader_top = statements(reader_body)
        reader_flow = " ".join(_guaranteed_statements(reader_body))
        if "start.Wait();" not in reader_flow:
            issues.append("reader: start barrier must execute before the loop")
        reader_loop = next((item for item in reader_top
                            if item.startswith("for (var index = 0; index < 200; index++)")), None)
        if reader_loop is None:
            issues.append("reader: snapshot loop must remain top-level")
        else:
            issues.extend(f"reader: {item}" for item in _ordered_issues(
                " ".join(_guaranteed_statements(_balanced_block(reader_loop))), (
                    "var snapshot = registry.Snapshot;",
                    "var enabled = snapshot.Find(Id)",
                    "var alias = enabled.Resources[Resource].Aliases.Single();",
                    "Expect(alias is",
                    "observations.Add((snapshot, enabled, alias));",
                )))

        writer_body = _task_run_body(writer)
        writer_top = statements(writer_body)
        writer_flow = " ".join(_guaranteed_statements(writer_body))
        if "start.Wait();" not in writer_flow:
            issues.append("writer: start barrier must execute before the loop")
        writer_loop = next((item for item in writer_top
                            if item.startswith("for (var index = 0; index < 80; index++)")), None)
        if writer_loop is None:
            issues.append("writer: replacement loop must remain top-level")
        else:
            issues.extend(f"writer: {item}" for item in _ordered_issues(
                " ".join(_guaranteed_statements(_balanced_block(writer_loop))), (
                    "File.WriteAllText(resourcePath, "
                    "JsonSerializer.Serialize(new { aliases = new[] { alias } }));",
                    "Thread.Yield();",
                )))
    return issues


class ExtensionBoundaryTests(unittest.TestCase):
    def assert_ordered(self, code, *fragments):
        offset = 0
        for fragment in fragments:
            pos = code.find(fragment, offset)
            self.assertNotEqual(pos, -1, f"Missing or out of order: {fragment}")
            offset = pos + len(fragment)

    def test_logchecks_links_each_source_once(self):
        project = ET.parse(CHECKS / "Yomori.LogChecks.csproj")
        linked = Counter()
        for item in project.findall(".//Compile[@Include]"):
            for pattern in item.attrib["Include"].replace("\\", "/").split(";"):
                if "$(" not in pattern:
                    linked.update(path.resolve() for path in CHECKS.glob(pattern))
        for source in [CHECKS / "Program.cs", FIXTURE, *MODULE.rglob("*.cs")]:
            self.assertEqual(linked[source], 1, source.name)
        default = default_tests(CHECKS / "Program.cs", asynchronous=False)
        checks = read_csharp(FIXTURE, keep_literals=False)
        methods = re.findall(r"public static void (Check\w+)\(\)", checks)
        self.assertLessEqual({"CheckContract", "CheckPaths", "CheckUpdates"}, set(methods))
        for name in methods:
            callback = f"ExtensionManifestChecks.{name})"
            self.assertEqual(default.count('("", ' + callback), 1, name)
            self.assertEqual(sum(item.count(callback) for item in default), 1, name)

    def test_logchecks_supplies_the_real_built_in_catalog(self):
        checks = read_csharp(FIXTURE, keep_literals=False)
        self.assertIn("BuiltIns() => BuiltInCatalog.Default.Descriptions.Select(descriptor => "
                      "new ExtensionManifest(ExtensionKind.BuiltIn, descriptor.AdapterId,", " ".join(checks.split()))
        self.assertTrue(method(checks, "CheckContract").startswith(
            "var registered = BuiltIns(); var validator = new ExtensionManifestValidator(Host, registered);"))
        validator = "var validator = new ExtensionManifestValidator(Host, BuiltIns());"
        self.assertTrue(method(checks, "CheckPaths").startswith(validator))
        self.assertEqual(statements(method(checks, "CheckPaths"))[-1], "CheckReparsePoints();")
        self.assertTrue(method(checks, "CheckUpdates").startswith(
            f"using var temp = new TempDirectory(); {validator} var reader = new ExtensionPackageReader(temp.Path, validator);"))

    def test_early_manifest_rejections_keep_captured_stable_id(self):
        checks = read_csharp(FIXTURE)
        contract = method(checks, "CheckContract")
        for fragment in (
            'Manifest.Replace("1.0.0", "1.0")',
            "版本必须包含主、次和修订三个数字。",
            "扩展清单的 packageVersion 版本格式无效。",
            "磁盘清单只允许数据包。",
            "契约主版本必须是整数。",
            "扩展清单的 requiredCapabilities 只能包含文本。",
            "扩展清单的 minimumHostVersion 版本格式无效。",
            "扩展清单含有未允许的字段。",
            "invalidId.StableId is null",
            "duplicateId.StableId is null",
        ):
            self.assertIn(fragment, contract)
        for fragment in (
            "validator.ReadDataPack(Bytes(Manifest), capturedIds.Add);",
            "capturedIds.Count == 1 && capturedIds[0] == Id",
            'ExpectNoCapturedId(AddField("\\"id\\":\\"" + Id + "\\""), "duplicate ID");',
            'ExpectNoCapturedId(Manifest.Replace(Id, "Demo"), "invalid ID");',
            'ExpectNoCapturedId(Manifest.Replace("\\"id\\":\\"" + Id + "\\"", "\\"id\\":1"), "non-string ID");',
            "An ambiguous or invalid extension ID must not be captured",
        ):
            self.assertIn(fragment, contract)
        candidates = method(checks, "CheckCandidates")
        for fragment in (
            'alphaManifest.Replace("1.0.0", "1.0")',
            "earlyRejected.Failures.TryGetValue(Id, out var earlyFailure)",
            "earlyCandidate.ExtensionId == Id",
            "ReferenceEquals(earlyRejected.Find(Id), initial.Find(Id))",
        ):
            self.assertIn(fragment, candidates)

    def test_updates_exercises_in_place_recovery_and_isolation(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        for name in ("CheckUpdates", "CheckInPlaceRecovery"):
            self.assertNotRegex(method(masked, name), r"\breturn\s*;")
        updates = statements(method(masked, "CheckUpdates"))
        self.assertEqual(updates[-2:], [
            "CheckInPlaceRecovery(reader, temp.Path);",
            "CheckCandidates();",
        ])
        self.assertEqual(method(checks, "Expect"), "if (!condition) throw new InvalidOperationException(reason);")
        recovery = statements(method(checks, "CheckInPlaceRecovery"))
        original = re.search(r'^    private const string Id = "([^"]+)";', checks, re.M)
        self.assertIsNotNone(original)
        other = [part for part in recovery if part.startswith("const string otherId = ")]
        self.assertEqual(len(other), 1)
        self.assertRegex(other[0], r'^const string otherId = "[^"]+";$')
        self.assertNotEqual(other[0], f'const string otherId = "{original[1]}";')

        # Validate the called helper separately. Assertions in another local
        # function, an unused lambda or the JSON template cannot satisfy it.
        helpers = [part for part in recovery if part.startswith("static EnabledExtension ExpectSuccess(")]
        self.assertEqual(len(helpers), 1)
        helper = statements(helpers[0].partition("{")[2][:-1])
        self.assertEqual(len(helper), 4)
        self.assertEqual(helper[:2], [
            "var snapshot = decision.Enabled ?? throw new InvalidOperationException(decision.Failure);",
            "var data = snapshot.Resources[Resource];"])
        self.assertEqual(assertion_condition(helper[2], "Expect"),
                         'decision.Failure is null && snapshot.Manifest.Id == id && '
                         'data.Aliases.Single() == alias && data.Fields["status"] == status')
        self.assertEqual(helper[-1], "return snapshot;")

        def resource(alias, status):
            data = json.dumps({"aliases": [alias], "fields": {"status": status}},
                              ensure_ascii=False, separators=(",", ":"))
            return f'File.WriteAllText(resourcePath, """{data}""");'

        # Compare the direct writes, reads and assertions in execution order.
        # Leave diagnostic text and unrelated setup out of the comparison.
        steps = []
        for part in recovery:
            if part.startswith("Expect("):
                steps.append(assertion_condition(part, "Expect"))
            elif part.startswith(("File.WriteAllText(", "ExpectSuccess(", "var retainedData = ")) or re.match(
                    r"var \w+ = (?:ExpectSuccess\()?reader\.Check\(", part):
                steps.append(part)
            elif part.startswith("var retained = "):
                self.assertTrue(part.startswith("var retained = failed.Enabled ?? throw new InvalidOperationException("))
                steps.append("var retained = failed.Enabled")

        self.assertEqual(steps, [
            "File.WriteAllText(manifestPath, manifest);",
            resource("旧别名", "旧状态"),
            'var previous = ExpectSuccess(reader.Check(Id, [folder], null), Id, "旧别名", "旧状态");',
            'File.WriteAllText(resourcePath, "{");',
            "var failed = reader.Check(Id, [folder], previous);",
            "!string.IsNullOrWhiteSpace(failed.Failure)",
            "var retained = failed.Enabled",
            "retained.Manifest.Id == Id",
            "var retainedData = retained.Resources[Resource];",
            'retainedData.Aliases.Single() == "旧别名"',
            'retainedData.Fields["status"] == "旧状态"',
            "File.WriteAllText(manifestPath, manifest.Replace(Id, otherId));",
            "var wrongPrevious = reader.Check(otherId, [folder], previous);",
            "!string.IsNullOrWhiteSpace(wrongPrevious.Failure) && wrongPrevious.Enabled is null",
            "var noPrevious = reader.Check(otherId, [folder], null);",
            "!string.IsNullOrWhiteSpace(noPrevious.Failure) && noPrevious.Enabled is null",
            resource("另一别名", "另一状态"),
            'ExpectSuccess(reader.Check(otherId, [folder], null), otherId, "另一别名", "另一状态");',
            "File.WriteAllText(manifestPath, manifest);",
            resource("新别名", "新状态"),
            'ExpectSuccess(reader.Check(Id, [folder], retained), Id, "新别名", "新状态");',
        ])

    def test_candidates_are_scanned_and_isolated_in_default_checks(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        candidate_method = method(checks, "CheckCandidates")
        candidates = statements(candidate_method)
        flow = statements(method(masked, "CheckCandidates"))
        self.assertNotRegex(method(masked, "CheckCandidates"), r"\breturn\s*;")
        self.assertIn("var registry = new ExtensionCandidateRegistry(reader);", candidates)
        self.assertIn("var initial = registry.Scan();", candidates)
        self.assertIn('var cross = fresh.Check(Id, ["other"]);', candidate_method)
        self.assertIn('var retained = registry.Check(Id, ["alpha"]);', candidate_method)
        self.assertIn("var ambiguous = registry.Scan();", candidates)
        self.assertIn("Directory.Delete(copy, true);", candidates)
        self.assertIn("var hostRejected = registry.Scan();", candidates)
        self.assertIn("var contractRejected = registry.Scan();", candidates)
        self.assertEqual(flow[-1], "CheckConcurrentSnapshots();")
        self.assertLess(candidates.index("var ambiguous = registry.Scan();"),
                        candidates.index("Directory.Delete(copy, true);"))
        self.assertLess(candidates.index("Directory.Delete(copy, true);"),
                        candidates.index("var hostRejected = registry.Scan();"))
        self.assertGreaterEqual(sum(part.startswith("var ") and ".Scan();" in part
                                    for part in candidates), 5)

        conditions = [assertion_condition(part, "Expect") for part in candidates
                      if part.startswith("Expect(")]
        self.assertTrue(any("initial.Find(Id)?.Resources[Resource].Aliases.Single()" in item and
                            'initial.Find("demo.other")?.Resources[Resource].Aliases.Single()' in item
                            for item in conditions))
        self.assertTrue(any("failed.Failures.ContainsKey(Id)" in item and
                            "ReferenceEquals(initial.Find(Id), failed.Find(Id))" in item and
                            "initial.Find(\"demo.other\")" in item for item in conditions))
        self.assertTrue(any("cross.Enabled is null" in item and
                            "fresh.Snapshot.Find(Id) is null" in item and
                            'fresh.Snapshot.Find("demo.other") is null' in item for item in conditions))
        self.assertTrue(any("ReferenceEquals(retained.Enabled, failed.Find(Id))" in item and
                            'registry.Snapshot.Find("demo.other")' in item for item in conditions))
        self.assertTrue(any('ambiguousFailure == "同一扩展 ID 存在多个候选包，请先确认版本。"' in item and
                            "ReferenceEquals(ambiguous.Find(Id), updated.Find(Id))" in item
                            for item in conditions))
        self.assertTrue(any('hostCandidate.ExtensionId == Id' in item and
                            'hostFailure == "当前宿主版本低于扩展要求。"' in item and
                            "ReferenceEquals(hostRejected.Find(Id), updated.Find(Id))" in item
                            for item in conditions))
        self.assertTrue(any('contractCandidate.ExtensionId == Id' in item and
                            'contractFailure == "扩展契约主版本不兼容。"' in item and
                            "ReferenceEquals(contractRejected.Find(Id), updated.Find(Id))" in item
                            for item in conditions))
        self.assertTrue(any("!rejected.Failures.ContainsKey(Id)" in item and
                            "builtInCandidate.ExtensionId == builtInId" in item and
                            'builtInFailure == "数据包不能覆盖内置扩展。"' in item and
                            'futureCandidate.ExtensionId == "demo.future"' in item and
                            'futureFailure == "当前宿主版本低于扩展要求。"' in item
                            for item in conditions))
        self.assertTrue(any('missing.Failures.TryGetValue("demo.other", out var missingOtherFailure)' in item and
                            'ReferenceEquals(missing.Find("demo.other"), rejected.Find("demo.other"))' in item
                            for item in conditions))
        self.assertTrue(any("!string.IsNullOrEmpty(missingRootFailure)" in item and
                            "ReferenceEquals(missingRoot.Find(Id), baseline.Find(Id))" in item and
                            'ReferenceEquals(missingRoot.Find("demo.other"), baseline.Find("demo.other"))' in item and
                            'missingRoot.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名"' in item and
                            'missingRoot.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新"' in item
                            for item in conditions))
        self.assertTrue(any("!string.IsNullOrEmpty(wrongRootFailure)" in item and
                            "ReferenceEquals(wrongRoot.Find(Id), baseline.Find(Id))" in item and
                            'ReferenceEquals(wrongRoot.Find("demo.other"), baseline.Find("demo.other"))' in item and
                            'wrongRoot.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名"' in item and
                            'wrongRoot.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新"' in item
                            for item in conditions))

    def test_reparse_point_checks_require_real_links_without_successful_skip(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        paths_flow = method(masked, "CheckPaths")
        paths = statements(paths_flow)
        self.assertEqual(paths[-1], "CheckReparsePoints();")
        self.assertEqual(paths_flow_issues(paths_flow), [],
                         "CheckPaths must reach the real link check without a conditional gate or return.")
        reparse = method(checks, "CheckReparsePoints")
        reparse_flow = method(masked, "CheckReparsePoints")
        self.assertEqual(reparse_flow_issues(reparse, reparse_flow), [],
                         "Reparse checks must execute real link checks and fail explicitly.")
        self.assertNotIn("SKIP", reparse)
        self.assertNotRegex(reparse_flow, r"\breturn\s*;")
        self.assertTrue(_is_windows_fail_fast_guard(statements(reparse_flow)[0]),
                        "non-Windows hosts must fail before the link test")
        self.assertIn(
            'throw new InvalidOperationException( '
            '"Extension reparse-point check could not create symbolic links: " + error.Message, error);',
            reparse,
        )
        self.assert_ordered(
            reparse,
            "Directory.CreateSymbolicLink(candidateLink, target);",
            "Directory.CreateSymbolicLink(rootLink, root);",
            "Expect((File.GetAttributes(candidateLink) & FileAttributes.ReparsePoint) != 0 &&",
            "var scanned = registry.Scan();",
            'linked.Failure == "扩展路径不允许重解析点。"',
            'var fallback = reader.Check(Id, ["linked"], previous);',
            "ReferenceEquals(fallback.Enabled, previous)",
            "var linkedRoot = new ExtensionPackageReader(rootLink, validator).Discover();",
            'linkedRoot.Failure == "扩展路径不允许重解析点。" && linkedRoot.Candidates.IsEmpty',
            "Directory.Delete(link);",
        )

    def test_snapshot_concurrency_publishes_replaced_immutable_references(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        concurrency = method(checks, "CheckConcurrentSnapshots")
        concurrency_flow = method(masked, "CheckConcurrentSnapshots")
        self.assertEqual(concurrency_flow_issues(concurrency_flow), [],
                         "Concurrency checks must keep their tasks and assertions unconditionally reachable.")
        self.assertEqual(statements(concurrency_flow)[0], "using var temp = new TempDirectory();")
        self.assert_ordered(
            concurrency,
            "var observations = new ConcurrentBag<(",
            "using var start = new ManualResetEventSlim(false);",
            "Enumerable.Range(0, 4).Select(_ => Task.Run(() =>",
            "start.Wait();",
            "var snapshot = registry.Snapshot;",
            "observations.Add((snapshot, enabled, alias));",
            'var decision = registry.Check(Id, ["alpha"]);',
            "var snapshot = registry.Scan();",
            "Thread.Yield();",
            "start.Set();",
            "Task.WaitAll(readers.Append(writer).ToArray());",
            "foreach (var observation in observations)",
            "ReferenceEquals(observation.Snapshot.Find(Id), observation.Enabled)",
            "ReferenceEquals(initial.Find(Id), initialSnapshot)",
        )
        self.assertIn("File.WriteAllText(resourcePath, JsonSerializer.Serialize(new { aliases = new[] { alias } }));",
                      concurrency)

    def test_control_flow_guards_reject_disabled_or_early_return_variants(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        reparse_original = method(checks, "CheckReparsePoints")
        reparse = method(masked, "CheckReparsePoints")
        reparse_anchor = "using var temp = new TempDirectory();"
        self.assertIn(reparse_anchor, reparse)
        self.assertEqual(reparse_flow_issues(reparse_original, reparse), [])

        paths = method(masked, "CheckPaths")
        self.assertEqual(paths_flow_issues(paths), [])
        early_return = paths.replace(
            "var validator = new ExtensionManifestValidator(Host, BuiltIns());",
            "var validator = new ExtensionManifestValidator(Host, BuiltIns()); return;",
            1,
        )
        self.assertNotEqual(early_return, paths)
        self.assertTrue(paths_flow_issues(early_return))

        runtime_return = paths.replace(
            "CheckReparsePoints();",
            "if (DateTime.UtcNow.Ticks > 0) return; CheckReparsePoints();",
            1,
        )
        self.assertNotEqual(runtime_return, paths)
        self.assertTrue(paths_flow_issues(runtime_return))

        paths_variants = {
            "unconditional-throw":
                "throw new InvalidOperationException(); CheckReparsePoints();",
            "constant-true-throw":
                "if (true) { throw new InvalidOperationException(); } CheckReparsePoints();",
            "conditional-throw":
                "if (DateTime.UtcNow.Ticks > 0) throw new InvalidOperationException(); "
                "CheckReparsePoints();",
            "conditional-call":
                "if (OperatingSystem.IsWindows()) { CheckReparsePoints(); }",
            "loop-call":
                "for (var index = 0; index < 1; index++) { CheckReparsePoints(); }",
            "call-in-block-lambda":
                "Action disabled = () => { CheckReparsePoints(); };",
            "call-in-expression-lambda":
                "Action disabled = () => CheckReparsePoints();",
            "call-in-delegate":
                "Action disabled = delegate { CheckReparsePoints(); };",
            "call-in-generic-local-function":
                "void Disabled<T>() where T : class { CheckReparsePoints(); }",
            "call-in-expression-local-function":
                "void Disabled() => CheckReparsePoints();",
        }
        for name, replacement in paths_variants.items():
            with self.subTest(paths=name):
                variant = paths.replace("CheckReparsePoints();", replacement, 1)
                self.assertNotEqual(variant, paths)
                self.assertTrue(paths_flow_issues(variant), name)

        reparse_wrappers = {
            "if-false": "if (false) {",
            "if-literal-false": "if (1 == 0) {",
            "if-negated-true": "if (!true) {",
            "while-false": "while (false) {",
            "while-literal-false": "while (1 > 2) {",
            "for-literal-false": "for (; false;) {",
            "for-disabled-lt": "for (var disabled = 0; disabled < 0; disabled++) {",
            "for-disabled-le": "for (var disabled = 0; disabled <= -1; disabled++) {",
            "for-disabled-ne": "for (var disabled = 0; disabled != 0; disabled++) {",
            "for-disabled-eq": "for (var disabled = 0; disabled == -1; disabled++) {",
            "for-disabled-initial": "for (var disabled = 1; disabled < 1; disabled++) {",
            "foreach-empty": "foreach (var disabled in Array.Empty<int>()) {",
            "if-runtime-true": "if (DateTime.UtcNow.Ticks > 0) {",
            "if-windows": "if (OperatingSystem.IsWindows()) {",
            "while-runtime-true": "while (DateTime.UtcNow.Ticks > 0) {",
        }
        for name, prefix in reparse_wrappers.items():
            with self.subTest(reparse_wrapper=name):
                variant = reparse.replace(
                    reparse_anchor, reparse_anchor + " " + prefix + " ", 1) + " }"
                self.assertNotEqual(variant, reparse)
                self.assertTrue(reparse_flow_issues(reparse_original, variant), name)

        guard = statements(reparse)[0]
        if_guard = 'if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("");'
        compare_guard = (
            "if (OperatingSystem.IsWindows() == false) "
            'throw new InvalidOperationException("");'
        )
        early_exits = {
            "throw-after-windows-guard":
                reparse.replace(
                    guard,
                    guard + " throw new InvalidOperationException();",
                    1,
                ),
            "throw-after-if-windows-guard":
                reparse.replace(guard, if_guard, 1).replace(
                    if_guard,
                    if_guard + " throw new InvalidOperationException();",
                    1,
                ),
            "throw-after-compare-windows-guard":
                reparse.replace(guard, compare_guard, 1).replace(
                    compare_guard,
                    compare_guard + " throw new InvalidOperationException();",
                    1,
                ),
            "throw-after-using":
                reparse.replace(
                    reparse_anchor,
                    reparse_anchor + " throw new InvalidOperationException();",
                    1,
                ),
            "constant-true-throw-after-guard":
                reparse.replace(
                    guard,
                    guard + " if (true) { throw new InvalidOperationException(); }",
                    1,
                ),
            "constant-true-throw-after-using":
                reparse.replace(
                    reparse_anchor,
                    reparse_anchor + " if (true) { throw new InvalidOperationException(); }",
                    1,
                ),
            "conditional-throw-after-using":
                reparse.replace(
                    reparse_anchor,
                    reparse_anchor + " if (DateTime.UtcNow.Ticks > 0) "
                    "throw new InvalidOperationException();",
                    1,
                ),
            "return-after-using":
                reparse.replace(reparse_anchor, reparse_anchor + " return;", 1),
            "goto-after-using":
                reparse.replace(reparse_anchor, reparse_anchor + " goto Disabled;", 1),
            "environment-exit-after-using":
                reparse.replace(
                    reparse_anchor,
                    reparse_anchor + " Environment.Exit(1);",
                    1,
                ),
            "system-environment-exit-after-guard":
                reparse.replace(
                    guard,
                    guard + " System.Environment.Exit(1);",
                    1,
                ),
            "environment-failfast-after-using":
                reparse.replace(
                    reparse_anchor,
                    reparse_anchor + " Environment.FailFast(\"disabled\");",
                    1,
                ),
        }
        for name, variant in early_exits.items():
            with self.subTest(reparse_early_exit=name):
                self.assertNotEqual(variant, reparse)
                self.assertTrue(reparse_flow_issues(reparse_original, variant), name)

        callable_wrappers = (
            ("local-function", "void Disabled() {", " }"),
            ("generic-local-function", "void Disabled<T>() {", " }"),
            ("where-local-function", "void Disabled<T>() where T : class {", " }"),
            ("async-local-function", "async void Disabled() {", " }"),
            ("static-async-generic-where-local-function",
             "static async void Disabled<T>() where T : class {", " }"),
            ("unsafe-local-function", "unsafe void Disabled() {", " }"),
            ("block-lambda", "Action disabled = () => {", " };"),
            ("async-block-lambda", "Func<Task> disabled = async () => {", " };"),
            ("static-block-lambda", "Action disabled = static () => {", " };"),
            ("delegate", "Action disabled = delegate {", " };"),
            ("parameterized-delegate",
             "Action<object?> disabled = delegate (object? state) {", " };"),
            ("async-delegate", "Func<Task> disabled = async delegate {", " };"),
            ("static-delegate", "Action disabled = static delegate {", " };"),
            ("target-typed-new-delegate", "Action disabled = new(delegate {", " });"),
            ("nested-async-delegate",
             "var disabled = new Func<Task>(async delegate {", " });"),
        )
        for name, prefix, suffix in callable_wrappers:
            with self.subTest(reparse_callable_wrapper=name):
                variant = reparse.replace(
                    reparse_anchor, reparse_anchor + " " + prefix + " ", 1) + suffix
                self.assertNotEqual(variant, reparse)
                self.assertTrue(reparse_flow_issues(reparse_original, variant), name)

        candidate_link = "Directory.CreateSymbolicLink(candidateLink, target);"
        root_link = "Directory.CreateSymbolicLink(rootLink, root);"
        hidden_checks = {
            "delegate-hides-candidate-link":
                reparse.replace(
                    candidate_link,
                    "Action disabled = delegate { " + candidate_link + " };",
                    1,
                ),
            "where-local-hides-root-link":
                reparse.replace(
                    root_link,
                    "void Disabled<T>() where T : class { " + root_link + " }",
                    1,
                ),
            "expression-lambda-hides-candidate-link":
                reparse.replace(
                    candidate_link,
                    "Action disabled = () => " + candidate_link,
                    1,
                ),
            "expression-local-hides-candidate-link":
                reparse.replace(
                    candidate_link,
                    "DirectoryInfo Disabled() => " + candidate_link,
                    1,
                ),
            "async-local-hides-root-link":
                reparse.replace(
                    root_link,
                    "async void Disabled() { " + root_link + " }",
                    1,
                ),
        }
        for name, variant in hidden_checks.items():
            with self.subTest(reparse_hidden_check=name):
                self.assertNotEqual(variant, reparse)
                self.assertTrue(reparse_flow_issues(reparse_original, variant), name)

        concurrency = method(masked, "CheckConcurrentSnapshots")
        disabled_concurrency = concurrency.replace(
            reparse_anchor, reparse_anchor + " if (false) { ", 1) + " }"
        self.assertTrue(concurrency_flow_issues(disabled_concurrency))

        zero_iteration_concurrency = (
            concurrency.replace(
                reparse_anchor,
                reparse_anchor + " for (var disabled = 0; disabled < 0; disabled++) { ",
                1,
            ) + " }"
        )
        self.assertTrue(concurrency_flow_issues(zero_iteration_concurrency))

        observation_loop = concurrency.find("foreach (var observation in observations)")
        self.assertGreaterEqual(observation_loop, 0)
        disabled_loop = (concurrency[:observation_loop] + "if (false) { " +
                         concurrency[observation_loop:] + " }")
        self.assertTrue(concurrency_flow_issues(disabled_loop))

    def test_executable_alias_and_wrapped_termination_guards(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        reparse_original = method(checks, "CheckReparsePoints")
        reparse = method(masked, "CheckReparsePoints")
        reparse_anchor = "using var temp = new TempDirectory();"
        paths = method(masked, "CheckPaths")
        self.assertEqual(paths_flow_issues(paths), [])
        self.assertEqual(reparse_flow_issues(reparse_original, reparse), [])

        malicious = {
            "method-group-assignment":
                "Action<int> exit = Environment.Exit;",
            "cast-parentheses-alias-chain":
                "Action<int> exit = ((Action<int>)(global::System.Environment.Exit)); "
                "var alias = (Action<int>)(exit); ((Action<int>)(alias))(0);",
            "target-typed-new-method-group":
                "Action<int> exit = new(Environment.Exit); exit.Invoke(0);",
            "block-lambda-exit":
                "Action exit = () => { Environment.Exit(0); }; exit();",
            "expression-lambda-exit":
                "Action exit = () => Environment.Exit(0); exit.Invoke();",
            "delegate-exit-with-inner-alias":
                "Action exit = delegate { Action<int> inner = Environment.Exit; inner(0); }; exit();",
            "block-local-function-exit":
                "void ExitNow() { Environment.Exit(0); } ExitNow();",
            "expression-local-function-exit":
                "void ExitNow<T>() where T : class => Environment.Exit(0); ExitNow<string>();",
            "delegate-throw":
                "Action fail = delegate { throw new InvalidOperationException(); }; fail();",
            "lambda-throw":
                "Action fail = () => throw new InvalidOperationException(); fail.Invoke();",
            "block-local-function-throw":
                "void Fail() { throw new InvalidOperationException(); } Fail();",
            "expression-local-function-throw":
                "void Fail() => throw new InvalidOperationException(); Fail();",
            "conditional-throw":
                "var disabled = true ? throw new InvalidOperationException() : 0;",
            "reverse-conditional-throw":
                "var disabled = DateTime.UtcNow.Ticks > 0 ? 0 : "
                "throw new InvalidOperationException();",
            "switch-expression-throw":
                "var disabled = DateTime.UtcNow.Ticks switch "
                "{ > 0 => 1, _ => throw new InvalidOperationException() };",
        }
        for name, snippet in malicious.items():
            with self.subTest(paths=name):
                variant = paths.replace(
                    "CheckReparsePoints();", snippet + " CheckReparsePoints();", 1)
                self.assertNotEqual(variant, paths)
                self.assertTrue(paths_flow_issues(variant), name)
            with self.subTest(reparse=name):
                variant = reparse.replace(
                    reparse_anchor, reparse_anchor + " " + snippet, 1)
                self.assertNotEqual(variant, reparse)
                self.assertTrue(reparse_flow_issues(reparse_original, variant), name)

        normal_callbacks = {
            "lambda":
                "Action<int> callback = code => { Console.WriteLine(code); }; callback(0);",
            "delegate":
                "Action callback = delegate { Console.WriteLine(); }; callback();",
            "local-function":
                "void Log() { Console.WriteLine(); } Log();",
            "non-exit-method-group":
                "Action<int> write = Console.Write; write(0);",
            "conditional-value":
                "var selected = DateTime.UtcNow.Ticks > 0 ? 1 : 0;",
            "switch-value":
                "var selected = DateTime.UtcNow.Ticks switch { > 0 => 1, _ => 0 };",
        }
        for name, snippet in normal_callbacks.items():
            with self.subTest(normal_paths=name):
                variant = paths.replace(
                    "CheckReparsePoints();", snippet + " CheckReparsePoints();", 1)
                self.assertNotEqual(variant, paths)
                self.assertEqual(paths_flow_issues(variant), [], name)
            with self.subTest(normal_reparse=name):
                variant = reparse.replace(
                    reparse_anchor, reparse_anchor + " " + snippet, 1)
                self.assertNotEqual(variant, reparse)
                self.assertEqual(
                    reparse_flow_issues(reparse_original, variant), [], name)

        for name, snippet in {
            "unused-lambda":
                "Action unused = () => Environment.Exit(0);",
            "unused-delegate":
                "Action unused = delegate { throw new InvalidOperationException(); };",
            "null-coalescing-throw":
                "var value = Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException();",
            "normal-task-callback":
                "Task.Run(() => { Console.WriteLine(); });",
        }.items():
            with self.subTest(normal_flow=name):
                self.assertEqual(_flow_issues(snippet), [], name)

    def test_reparse_guards_accept_equivalent_windows_fail_fast_guards(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        reparse_original = method(checks, "CheckReparsePoints")
        reparse = method(masked, "CheckReparsePoints")
        guard = statements(reparse)[0]
        self.assertTrue(_is_windows_fail_fast_guard(guard))

        for name, replacement in {
            "if-throw":
                'if (!OperatingSystem.IsWindows()) '
                'throw new InvalidOperationException("");',
            "if-throw-block":
                'if (!OperatingSystem.IsWindows()) '
                '{ throw new InvalidOperationException(""); }',
            "if-compare-false":
                'if (OperatingSystem.IsWindows() == false) '
                'throw new InvalidOperationException("");',
            "if-extra-parentheses":
                'if ((!OperatingSystem.IsWindows())) '
                'throw new InvalidOperationException("");',
            "if-negated-parentheses":
                'if (!(OperatingSystem.IsWindows())) '
                'throw new InvalidOperationException("");',
            "if-reversed-false":
                'if (false == OperatingSystem.IsWindows()) '
                'throw new InvalidOperationException("");',
            "if-braced-multiline":
                'if (\n'
                '    OperatingSystem.IsWindows() == false\n'
                ')\n'
                '{\n'
                '    throw new InvalidOperationException("");\n'
                '}',
            "expect-extra-parentheses":
                'Expect((OperatingSystem.IsWindows()), "");',
            "if-system-qualified":
                'if (!System.OperatingSystem.IsWindows()) '
                'throw new InvalidOperationException("");',
            "if-system-compare-false":
                'if (System.OperatingSystem.IsWindows() == false) '
                'throw new InvalidOperationException("");',
            "if-system-compare-true-reversed":
                'if (true != System.OperatingSystem.IsWindows()) '
                'throw new InvalidOperationException("");',
            "if-system-is-false":
                'if (System.OperatingSystem.IsWindows() is false) '
                'throw new InvalidOperationException("");',
            "if-system-is-not-true":
                'if (System.OperatingSystem.IsWindows() is not true) '
                'throw new InvalidOperationException("");',
            "if-combined-or-false":
                'if (!OperatingSystem.IsWindows() || false) '
                'throw new InvalidOperationException("");',
            "if-system-bitwise-and-true":
                'if ((System.OperatingSystem.IsWindows() & true) == false) '
                'throw new InvalidOperationException("");',
            "if-system-bitwise-or-false":
                'if ((System.OperatingSystem.IsWindows() | false) == false) '
                'throw new InvalidOperationException("");',
            "if-system-xor-true":
                'if (System.OperatingSystem.IsWindows() ^ true) '
                'throw new InvalidOperationException("");',
            "if-windows-else-throw":
                'if (System.OperatingSystem.IsWindows() && true) { } '
                'else { throw new InvalidOperationException(""); }',
            "expect-system-and-true":
                'Expect(System.OperatingSystem.IsWindows() && true, "");',
            "expect-system-not-false":
                'Expect(System.OperatingSystem.IsWindows() != false, "");',
            "expect-negated-equals-false":
                'Expect(!System.OperatingSystem.IsWindows() == false, "");',
        }.items():
            with self.subTest(equivalent=name):
                variant = reparse.replace(guard, replacement, 1)
                self.assertEqual(reparse_flow_issues(reparse_original, variant), [], name)

        static_variant = "using static System.OperatingSystem; " + reparse.replace(
            guard,
            'if (IsWindows() == false) throw new InvalidOperationException("");',
            1)
        self.assertEqual(
            reparse_flow_issues(reparse_original, static_variant), [],
            "using static System.OperatingSystem")
        alias_variant = "using OS = System.OperatingSystem; " + reparse.replace(
            guard,
            'if (OS.IsWindows() is false) throw new InvalidOperationException("");',
            1)
        self.assertEqual(
            reparse_flow_issues(reparse_original, alias_variant), [],
            "using alias System.OperatingSystem")
        namespace_alias_variant = "using S = System; " + reparse.replace(
            guard,
            'if (S.OperatingSystem.IsWindows() == false) '
            'throw new InvalidOperationException("");',
            1)
        self.assertEqual(
            reparse_flow_issues(reparse_original, namespace_alias_variant), [],
            "using namespace alias System")
        static_alias_variant = (
            "using S = System; using static S.OperatingSystem; " +
            reparse.replace(
                guard,
                'if (!IsWindows()) throw new InvalidOperationException("");',
                1))
        self.assertEqual(
            reparse_flow_issues(reparse_original, static_alias_variant), [],
            "using static through namespace alias")

        for name, replacement in {
            "throw-on-windows":
                'if (OperatingSystem.IsWindows()) '
                'throw new InvalidOperationException("");',
            "system-throw-on-windows":
                'if (System.OperatingSystem.IsWindows()) '
                'throw new InvalidOperationException("");',
            "return-on-non-windows":
                'if (!OperatingSystem.IsWindows()) return;',
            "unbound-namespace-alias":
                'if (S.OperatingSystem.IsWindows() == false) '
                'throw new InvalidOperationException("");',
            "removed": "",
        }.items():
            with self.subTest(rejected=name):
                variant = reparse.replace(guard, replacement, 1)
                self.assertTrue(reparse_flow_issues(reparse_original, variant), name)

        late_guard = reparse.replace(guard, "", 1) + \
            ' if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("");'
        self.assertTrue(reparse_flow_issues(reparse_original, late_guard))

    def test_manifest_flow_analyzer_catches_delegate_and_async_bypasses(self):
        checks = read_csharp(FIXTURE)
        masked = read_csharp(FIXTURE, keep_literals=False)
        reparse_original = method(checks, "CheckReparsePoints")
        reparse = method(masked, "CheckReparsePoints")
        paths = method(masked, "CheckPaths")
        anchor = "using var temp = new TempDirectory();"
        self.assertEqual(paths_flow_issues(paths), [])
        self.assertEqual(reparse_flow_issues(reparse_original, reparse), [])

        malicious = {
            "task-run-block-exit":
                "Task.Run(() => { Environment.Exit(0); });",
            "task-run-expression-failfast":
                "Task.Run(() => Environment.FailFast(\"disabled\"));",
            "task-run-named-callback-exit":
                "Task.Run(action: () => Environment.Exit(0));",
            "thread-block-exit":
                "new Thread(() => { Environment.Exit(0); }).Start();",
            "thread-alias-exit":
                "Action exit = () => Environment.Exit(0); new Thread(exit).Start();",
            "target-typed-thread-exit":
                "Thread worker = new(() => Environment.Exit(0)); worker.Start();",
            "task-constructor-exit":
                "Task worker = new Task(() => Environment.Exit(0)); worker.Start();",
            "forwarded-method-group":
                "void Forward(Action<int> action) { action(0); } "
                "Forward(Environment.Exit);",
            "forwarded-lambda":
                "Action<Action> run = action => action(); "
                "run(() => Environment.Exit(0));",
            "forwarded-method-group-to-lambda-helper":
                "Action<Action> run = action => action(); run(Environment.Exit);",
            "forwarded-named-argument":
                "void Forward(Action<int> action) { action(0); } "
                "Forward(action: Environment.Exit);",
            "conditional-alias":
                "Action<int> exit = DateTime.UtcNow.Ticks > 0 ? "
                "Environment.Exit : null; exit(0);",
            "assignment-alias":
                "Action<int> exit = null; exit = Environment.Exit; exit(0);",
            "chained-assignment-alias":
                "Action<int> first = null, second = null; "
                "first = second = Environment.Exit; first(0);",
            "parenthesized-assignment-alias":
                "Action<int> exit = null; (exit) = Environment.Exit; exit(0);",
            "deconstruction-alias":
                "var (exit, other) = (Environment.Exit, 0); exit(0);",
            "typed-deconstruction-alias":
                "(Action<int> exit, int other) = (Environment.Exit, 0); exit(0);",
            "nested-deconstruction-alias":
                "var ((exit, other), value) = ((Environment.Exit, 0), 1); exit(0);",
            "array-initializer-alias":
                "Action<int>[] exits = new[] { Environment.Exit }; exits[0](0);",
            "collection-expression-alias":
                "Action<int>[] exits = [Environment.Exit]; exits[0](0);",
            "collection-spread-alias":
                "Action<int>[] exits = [.. new Action<int>[] { Environment.Exit }]; exits[0](0);",
            "foreach-array-initializer-alias":
                "foreach (Action<int> exit in new Action<int>[] { Environment.Exit }) exit(0);",
            "dynamic-invoke-method-group":
                "Action<int> exit = Environment.Exit; exit.DynamicInvoke(0);",
            "dynamic-invoke-lambda":
                "Action fail = () => throw new InvalidOperationException(); "
                "fail.DynamicInvoke();",
            "catch-assignment-alias":
                "try { } catch { Action<int> exit = Environment.Exit; exit(0); }",
            "bare-block-assignment-alias":
                "{ Action<int> exit = Environment.Exit; exit(0); }",
            "compound-assignment-alias":
                "Action exit = null; exit += Environment.Exit; exit();",
            "compound-assignment-lambda":
                "Action exit = () => { }; exit += () => Environment.Exit(0); exit();",
            "using-var-local-declaration":
                "using var exit = (Action)(() => Environment.Exit(0)); exit();",
            "using-typed-local-declaration":
                "using Action<int> exit = Environment.Exit; exit(0);",
            "returning-method-group-local-function":
                "Action<int> ExitNow() { return Environment.Exit; } ExitNow()(0);",
            "returning-expression-method-group":
                "Action<int> ExitNow() => Environment.Exit; ExitNow()(0);",
            "returning-lambda-local-function":
                "Func<Action> ExitNow() { return () => Environment.Exit(0); } ExitNow()();",
            "using-static-environment":
                "using static System.Environment; Exit(0);",
            "using-static-failfast":
                "using static System.Environment; FailFast(\"disabled\");",
            "using-alias-environment":
                "using Env = System.Environment; Env.Exit(0);",
            "using-global-alias-environment":
                "using Env = global::System.Environment; Env.FailFast(\"disabled\");",
            "using-system-namespace-alias":
                "using S = System; S.Environment.Exit(0);",
            "using-environment-alias-chain":
                "using S = System; using Env = S.Environment; Env.FailFast(\"disabled\");",
            "using-static-alias":
                "using S = System; using static S.Environment; Exit(0);",
        }
        for name, snippet in malicious.items():
            with self.subTest(flow=name):
                self.assertTrue(_flow_issues(snippet), name)
            with self.subTest(paths=name):
                variant = paths.replace(
                    "CheckReparsePoints();", snippet + " CheckReparsePoints();", 1)
                self.assertNotEqual(variant, paths)
                self.assertTrue(paths_flow_issues(variant), name)
            with self.subTest(reparse=name):
                variant = reparse.replace(anchor, anchor + " " + snippet, 1)
                self.assertNotEqual(variant, reparse)
                self.assertTrue(
                    reparse_flow_issues(reparse_original, variant), name)

        benign = {
            "normal-task-callback":
                "Task.Run(() => { Console.WriteLine(); });",
            "task-callback-return":
                "Task.Run(() => { if (DateTime.UtcNow.Ticks > 0) return; });",
            "normal-thread-callback":
                "new Thread(() => { Console.WriteLine(); }).Start();",
            "forwarded-benign":
                "Action<Action> run = action => action(); "
                "run(() => Console.WriteLine());",
            "conditional-benign":
                "Action<int> write = DateTime.UtcNow.Ticks > 0 ? "
                "Console.Write : null; write(0);",
            "array-benign":
                "Action<int>[] callbacks = new[] { Console.Write }; callbacks[0](0);",
            "dynamic-invoke-benign":
                "Action callback = () => Console.WriteLine(); callback.DynamicInvoke();",
            "catch-benign":
                "try { } catch { Action callback = () => Console.WriteLine(); callback(); }",
            "bare-block-benign":
                "{ Action callback = () => Console.WriteLine(); callback(); }",
            "returning-benign-local-function":
                "Func<Action> Get() { return () => Console.WriteLine(); } Get()();",
            "nested-unused-local-function":
                "{ void Unused() { Environment.Exit(0); } }",
            "nested-unused-local-function-benign-sibling":
                "{ { void Unused() { Environment.Exit(0); } } }",
            "loop-continue-position":
                "for (var index = 0; index < 2; index++) "
                "{ if (index == 0) continue; }",
            "loop-break-position":
                "foreach (var item in Array.Empty<int>()) "
                "{ if (item > 0) break; }",
            "switch-break-position":
                "switch (DateTime.UtcNow.Ticks) { case 0: break; default: break; }",
            "while-break-position":
                "while (DateTime.UtcNow.Ticks > 0) "
                "{ if (DateTime.UtcNow.Ticks > 1) break; }",
            "do-continue-position":
                "do { if (DateTime.UtcNow.Ticks > 1) continue; } "
                "while (DateTime.UtcNow.Ticks > 0);",
            "caught-throw":
                "try { throw new InvalidOperationException(); } catch { }",
            "caught-switch-throw":
                "try { var value = DateTime.UtcNow.Ticks switch "
                "{ > 0 => throw new InvalidOperationException(), _ => 0 }; } catch { }",
            "caught-conditional-throw":
                "try { var value = DateTime.UtcNow.Ticks > 0 ? "
                "throw new InvalidOperationException() : 0; } catch { }",
            "unreachable-else-throw":
                "if (true) { } else { throw new InvalidOperationException(); }",
            "unreachable-else-exit":
                "if (true) { } else { Environment.Exit(0); }",
            "coalescing-throw":
                "var value = Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException();",
            "coalescing-throw-in-conditional":
                "var value = DateTime.UtcNow.Ticks > 0 ? "
                "(Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException()) : 0;",
            "coalescing-throw-in-switch":
                "var value = DateTime.UtcNow.Ticks switch { > 0 => "
                "Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException(), _ => null };",
            "using-var-local-declaration-benign":
                "using var action = (Action)(() => Console.WriteLine()); action();",
            "using-typed-local-declaration-benign":
                "using Action action = () => Console.WriteLine(); action();",
            "foreach-array-benign":
                "foreach (var action in new Action[] "
                "{ () => Console.WriteLine() }) action();",
        }
        for name, snippet in benign.items():
            with self.subTest(normal_flow=name):
                self.assertEqual(_flow_issues(snippet), [], name)
            with self.subTest(normal_paths=name):
                variant = paths.replace(
                    "CheckReparsePoints();", snippet + " CheckReparsePoints();", 1)
                self.assertNotEqual(variant, paths)
                self.assertEqual(paths_flow_issues(variant), [], name)
            with self.subTest(normal_reparse=name):
                variant = reparse.replace(anchor, anchor + " " + snippet, 1)
                self.assertNotEqual(variant, reparse)
                self.assertEqual(
                    reparse_flow_issues(reparse_original, variant), [], name)

    def test_coalescing_throw_is_consistent_across_manifest_guards(self):
        masked = read_csharp(FIXTURE, keep_literals=False)
        paths = method(masked, "CheckPaths")
        reparse = method(masked, "CheckReparsePoints")
        concurrency = method(masked, "CheckConcurrentSnapshots")
        anchor = "using var temp = new TempDirectory();"
        reparse_original = method(read_csharp(FIXTURE), "CheckReparsePoints")
        snippets = {
            "direct": (
                "var value = Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException();"
            ),
            "conditional": (
                "var value = DateTime.UtcNow.Ticks > 0 ? "
                "(Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException()) : 0;"
            ),
            "switch": (
                "var value = DateTime.UtcNow.Ticks switch { > 0 => "
                "Environment.GetEnvironmentVariable(\"MISSING\") ?? "
                "throw new InvalidOperationException(), _ => null };"
            ),
        }
        for name, snippet in snippets.items():
            with self.subTest(coalescing_throw=name):
                self.assertEqual(_flow_issues(snippet), [], name)
                paths_variant = paths.replace(
                    "CheckReparsePoints();",
                    snippet + " CheckReparsePoints();",
                    1)
                reparse_variant = reparse.replace(
                    anchor, anchor + " " + snippet, 1)
                concurrency_variant = concurrency.replace(
                    anchor, anchor + " " + snippet, 1)
                self.assertEqual(paths_flow_issues(paths_variant), [], name)
                self.assertEqual(
                    reparse_flow_issues(reparse_original, reparse_variant),
                    [], name)
                self.assertEqual(
                    concurrency_flow_issues(concurrency_variant), [], name)

    def test_no_execution_download_or_app_dependencies(self):
        # A source guard for accidental coupling, not a runtime sandbox.
        forbidden = re.compile(
            r"\b(?:Process|ProcessStartInfo|Assembly|AssemblyLoadContext|Activator|NativeLibrary|LibraryImport|"
            r"HttpClient|WebClient|WebRequest|Socket|PowerShell|CSharpScript|AppConfig|MainViewModel)\b"
            r"|\bEnvironment\s*\.\s*(?:Exit|FailFast)\b"
            r"|\b(?:System\.(?:Net|Reflection|Runtime\.Loader)|Microsoft\.UI|Yomori\.(?:Services|Models))\b")
        native_forbidden = re.compile(
            r"\b(?:DllImport|UnmanagedCallersOnly|GetProcAddress|LoadLibrary|CreateFileA|"
            r"GetDelegateForFunctionPointer|GetFunctionPointerForDelegate)\b")
        sources = list(MODULE.rglob("*.cs"))
        self.assertTrue(sources)
        for source in sources:
            text = read_csharp(source)
            self.assertNotRegex(text, forbidden, source.name)
            if source.name != "ExtensionFileSystem.cs":
                self.assertNotRegex(text, native_forbidden, source.name)
                continue
            imports = re.findall(
                r'\[DllImport\(([^)\]]*)\)\](?:\s*\[[^\]]*\])*\s*'
                r'(?:private|internal|public)?\s*static\s+extern\s+[^(;]+?\s+(\w+)\s*\(',
                text)
            self.assertEqual(len(imports), 4)
            self.assertEqual(text.count("[DllImport("), 4)
            self.assertEqual({name for _, name in imports}, {
                "CreateFileW",
                "GetFileInformationByHandle",
                "GetFileInformationByHandleEx",
                "GetFinalPathNameByHandleW",
            })
            for attributes, name in imports:
                self.assertEqual(attributes.strip().split(",")[0].strip(), '"kernel32.dll"', name)
                self.assertNotRegex(attributes, r"\bEntryPoint\b", name)

    def test_only_reader_touches_the_file_system(self):
        file_system_api = re.compile(
            r"(?<!FileAttributes\.)\b(?:File|Directory|FileInfo|DirectoryInfo|FileStream|FileAccess|"
            r"FileMode|SafeFileHandle)\b")
        for source in MODULE.rglob("*.cs"):
            text = read_csharp(source)
            if source.name not in ("ExtensionPackageReader.cs", "ExtensionFileSystem.cs"):
                self.assertNotRegex(
                    text,
                    r"\b(?:File|Directory|FileInfo|DirectoryInfo|FileStream|FileAccess|"
                    r"FileMode|SafeFileHandle|FileAttributes)\b",
                    source.name)
                continue
            normalized = " ".join(text.split())
            if source.name == "ExtensionPackageReader.cs":
                self.assertNotRegex(text, file_system_api, source.name)
                for fragment in (
                    "using var root = ExtensionFileSystemRoot.Open(extensionRoot, trace: trace);",
                    "using var directory = root.OpenDirectory(folder);",
                    "var manifest = validator.ReadDataPack(directory.ReadFile(ManifestName, MaxManifestBytes), trace: trace);",
                    "var bytes = directory.ReadFile(path, Math.Min(MaxResourceBytes, remaining));",
                    "var parsed = validator.ReadDataPackCandidate("
                    "directory.ReadFile(ManifestName, MaxManifestBytes), trace);",
                    "FileAttributes.ReparsePoint",
                    "FileAttributes.Directory",
                ):
                    self.assertIn(fragment, normalized, source.name)
                continue

            self.assertEqual(set(re.findall(r"\bFileAccess\.(\w+)", text)), {"Read"})
            self.assertEqual(set(re.findall(r"\bFileMode\.(\w+)", text)), set())
            self.assertEqual(set(re.findall(r"\b(?:File|Directory)\.(\w+)", text)), set())
            self.assertEqual(len(re.findall(r"\bFileStream\b", text)), 1, source.name)
            self.assertEqual(len(re.findall(r"\bnew\s+FileStream\s*\(", text)), 1, source.name)
            self.assertIn(
                "using var stream = new FileStream(file, FileAccess.Read, "
                "bufferSize: 4096, isAsync: false);",
                normalized,
                source.name)
            self.assertIn("stream.ReadExactly(bytes);", normalized, source.name)
            self.assertIn(
                "CreateFileW(path, desiredAccess, shareMode, IntPtr.Zero, OpenExisting, "
                "FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero)",
                normalized,
                source.name)
            self.assertEqual(len(re.findall(r"\bCreateFileW\s*\(", text)), 2, source.name)
            self.assertIn("FileFlagOpenReparsePoint", text)
            self.assertIn("FileFlagBackupSemantics", text)
            self.assertIn("OpenExisting", text)
            self.assertIn("GetFileInformationByHandleEx", text)
            self.assertIn("GetFinalPathNameByHandleW", text)
            self.assertIn("(attributes & FileAttributes.ReparsePoint) != 0", normalized)
            self.assertIn("IsWithinOrEqual(final.FullPath, parentFullPath)", normalized)
            self.assertIn("IsWithinOrEqual(final.FullPath, rootFullPath)", normalized)
            self.assertNotRegex(text, r"\b(?:GenericWrite|FileWriteData|FileAppendData|"
                                      r"FileShareDelete|DeleteFile|ReplaceFile|MoveFile)\b")
            self.assertNotRegex(text, r"\bFileAccess\.(?:Write|ReadWrite)\b")
            self.assertNotRegex(text, r"\bFileMode\.(?:Create|Append|OpenOrCreate|Truncate)\b")
            self.assertNotRegex(text, r"\b(?:File|Directory)\.(?:Write|Append|Delete|Move|Copy|Create)\w*\b")


if __name__ == "__main__":
    unittest.main()
