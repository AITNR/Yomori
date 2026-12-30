"""Offline P12 source checks. C# behavior and UI rendering require separate verification."""

from math import prod
from pathlib import Path
import re
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp, statements
else:
    from _csharp_checks import method, read_csharp, statements


MODULE = Path(__file__).resolve().parents[1] / "src/Yomori.App/Modules/Extensions"
READER = read_csharp(MODULE / "ExtensionPackageReader.cs")
FILESYSTEM = read_csharp(MODULE / "ExtensionFileSystem.cs")
REGISTRY = read_csharp(MODULE / "ExtensionCandidateRegistry.cs")
VALIDATOR = read_csharp(MODULE / "ExtensionManifestValidator.cs")
CONTRACT = read_csharp(MODULE / "ExtensionManifest.cs")


def _balanced_block(code, start=0):
    opening = code.find("{", start)
    if opening < 0:
        raise AssertionError("Missing C# block")
    depth = 0
    for index in range(opening, len(code)):
        if code[index] == "{":
            depth += 1
        elif code[index] == "}":
            depth -= 1
            if depth == 0:
                return code[opening + 1:index]
    raise AssertionError("Unbalanced C# block")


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


def _strip_outer_parens(text):
    text = text.strip()
    while text.startswith("(") and _matching_paren(text, 0) == len(text) - 1:
        text = text[1:-1].strip()
    return text


def _csharp_uint_mask(code, name):
    definitions = dict(re.findall(r"private const uint (\w+) = ([^;]+);", code))

    def resolve(expression, stack=()):
        value = 0
        for term in expression.split("|"):
            term = term.strip()
            if re.fullmatch(r"0x[0-9A-Fa-f]+", term):
                part = int(term, 16)
            elif term in definitions and term not in stack:
                part = resolve(definitions[term], stack + (term,))
            else:
                raise ValueError(term)
            value |= part
        return value

    try:
        return resolve(definitions[name])
    except (KeyError, ValueError):
        return None


def _if_parts(statement):
    text = statement.strip()
    match = re.match(r"^if\s*\(", text)
    if not match:
        return None
    opening = text.find("(", match.start())
    closing = _matching_paren(text, opening)
    return text[opening + 1:closing], text[closing + 1:].strip()


def _body_statements(body):
    body = body.strip()
    if body.startswith("{"):
        return statements(_balanced_block(body))
    return statements(body)


def _nested_method_body(code, signature):
    start = code.find(signature)
    if start < 0:
        raise AssertionError(f"Missing C# member: {signature}")
    return " ".join(_balanced_block(code, start).split())


def _dll_imports(code):
    return re.findall(
        r'\[DllImport\("([^"]+)"([^\]]*)\)\](?:\s*\[[^\]]*\])*\s*'
        r'(?:private|internal|public|protected)\s+static\s+extern\s+[^;(]*?\b([A-Za-z_]\w*)\s*\(',
        code,
    )


def _is_null_return_guard(statement):
    parts = _if_parts(statement)
    if parts is None:
        return False
    condition, body = parts
    return _strip_outer_parens(condition) == "captureId is null" and \
        _body_statements(body) == ["return;"]


def _is_guarded_capture_invoke(statement):
    parts = _if_parts(statement)
    if parts is None:
        return False
    condition, body = parts
    clauses = []
    for part in statements(_strip_outer_parens(condition), "&&"):
        part = part.strip()
        if part.endswith("&&"):
            part = part[:-2].strip()
        clauses.append(_strip_outer_parens(part))
    expected = ["IsIdentifier(stableId)", "stableId is not null"]
    return sorted(clauses) == expected and _body_statements(body) == ["captureId(stableId);"]


def capture_identifier_issues(code):
    issues = []
    if re.search(r"\\[uU]", code):
        issues.append("CaptureIdentifier must not hide identifiers with Unicode escapes")
        return issues
    if "$" in code:
        issues.append("CaptureIdentifier must not execute callbacks from interpolated strings")
        return issues
    uses = re.findall(r"\bcaptureId\b", code)
    if len(uses) != 2:
        issues.append("CaptureIdentifier must only test and invoke the callback once")

    top_level = statements(code)
    if len(top_level) != 3:
        issues.append("CaptureIdentifier must keep its null guard, try body and catch as top-level flow")
        return issues
    null_guard, try_statement, catch_statement = top_level
    if not _is_null_return_guard(null_guard):
        issues.append("CaptureIdentifier must return before touching the root when no callback exists")
    if not try_statement.startswith("try {"):
        issues.append("CaptureIdentifier must enumerate inside the defensive try block")
        return issues
    if "captureId" in catch_statement:
        issues.append("CaptureIdentifier must not invoke the callback from its catch block")

    body = statements(_balanced_block(try_statement))
    if len(body) != 3:
        issues.append("CaptureIdentifier must initialize, enumerate and invoke as three separate steps")
        return issues
    if body[0] != "string? stableId = null;":
        issues.append("CaptureIdentifier must initialize stableId before scanning")
    if not body[1].startswith("foreach (var property in root.EnumerateObject())"):
        issues.append("CaptureIdentifier must scan the root properties before invoking")
    else:
        loop = _balanced_block(body[1], body[1].find("root.EnumerateObject"))
        if "captureId" in loop or "Invoke" in loop:
            issues.append("CaptureIdentifier must not invoke the callback inside the property loop")
        loop_flow = statements(loop)
        expected_loop = [
            'if (property.Name != "") continue;',
            "if (stableId is not null || property.Value.ValueKind != JsonValueKind.String) return;",
            "stableId = property.Value.GetString();",
        ]
        if loop_flow != expected_loop:
            issues.append("CaptureIdentifier must finish duplicate, type and ID checks before assigning")

    if not _is_guarded_capture_invoke(body[2]):
        issues.append("CaptureIdentifier must invoke once after the loop only for a unique valid string ID")
    return issues


def extension_file_system_issues(code):
    issues = []
    legacy = re.compile(
        r"\b(?:CheckDirectory|CheckRoot)\s*\(|"
        r"\bFile\.(?:GetAttributes|Open|OpenRead|OpenHandle|ReadAllBytes|ReadAllText|Exists)\b|"
        r"\bDirectory\.(?:EnumerateDirectories|EnumerateFiles|GetDirectories|GetFiles|Exists)\b|"
        r"\b(?:FileInfo|DirectoryInfo|FileSystemWatcher)\b|"
        r"\bnew\s+FileStream\s*\((?!\s*file\b)")
    if legacy.search(code):
        issues.append("ExtensionFileSystem must not fall back to path-based file access")
    if re.search(r"\b_rootHandle\b", code):
        issues.append("volume and extension root handles must have distinct names")
    for field in ("_volumeRootHandle", "_extensionRootHandle"):
        if f"private readonly SafeFileHandle {field};" not in code:
            issues.append(f"missing {field} ownership")

    for name, expected in {
        "FileListDirectory": 0x0001,
        "FileReadAttributes": 0x0080,
        "Synchronize": 0x00100000,
        "DirectoryValidationAccess": 0x0080 | 0x00100000,
        "DirectoryEnumerationAccess": 0x0001 | 0x0080 | 0x00100000,
    }.items():
        if _csharp_uint_mask(code, name) != expected:
            issues.append(f"{name} must have access mask 0x{expected:X}")

    def require(member, *fragments):
        try:
            body = method(code, member)
        except AssertionError as error:
            issues.append(str(error))
            return ""
        for fragment in fragments:
            if fragment not in body:
                issues.append(f"{member} missing: {fragment}")
        return body

    def require_ordered(member, *fragments):
        body = require(member)
        offset = 0
        for fragment in fragments:
            position = body.find(fragment, offset)
            if position < 0:
                issues.append(f"{member} missing or out of order: {fragment}")
                continue
            offset = position + len(fragment)
        return body

    require(
        "ExtensionFileSystemRoot",
        "_volumeRootHandle = volumeRootHandle;",
        "_extensionRootHandle = extensionRootHandle;",
        "HandlePath = path.HandlePath;",
        "FullPath = path.FullPath;",
    )
    open_root = require_ordered(
        "ExtensionFileSystemRoot Open",
        "if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(",
        "var fullPath = ValidateRootPath(root);",
        "var drive = Path.GetPathRoot(fullPath);",
        "if (string.IsNullOrEmpty(drive)) throw new InvalidDataException(",
        "var handles = new List<SafeFileHandle>();",
        "var segments = fullPath[drive.Length..].Split(",
        "StringSplitOptions.RemoveEmptyEntries);",
        "var volumeRootHandle = OpenHandle(drive, segments.Length == 0 ? DirectoryEnumerationAccess : "
        "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
        "handles.Add(volumeRootHandle);",
        "var validated = Validate(volumeRootHandle, directory: true, parentFullPath: null, rootFullPath: null);",
        "var extensionRootHandle = volumeRootHandle;",
        "for (var index = 0; index < segments.Length; index++)",
        "var isExtensionRoot = index == segments.Length - 1;",
        "var childHandle = OpenHandle(CombineHandlePath(validated.HandlePath, segments[index]), "
        "isExtensionRoot ? DirectoryEnumerationAccess : DirectoryValidationAccess, "
        "FileShareRead | FileShareWrite);",
        "handles.Add(childHandle);",
        "validated = Validate(childHandle, directory: true, validated.FullPath, rootFullPath: null, "
        "volumeRootHandle: volumeRootHandle);",
        "if (isExtensionRoot) extensionRootHandle = childHandle;",
        "return new(handles, volumeRootHandle, extensionRootHandle, validated, scanToken, trace);",
        "for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();",
    )
    if open_root:
        if open_root.count("OpenHandle(") != 2:
            issues.append("ExtensionFileSystemRoot Open must open the volume root and each extension path level")
        if open_root.count("Validate(") != 2:
            issues.append("ExtensionFileSystemRoot Open must validate the volume root and each extension path level")
        if "new(handles, volumeRootHandle, volumeRootHandle" in open_root:
            issues.append("ExtensionFileSystemRoot must retain the real extension root handle")

    require(
        "void Dispose",
        "if (_disposed) return;",
        "for (var index = _handles.Count - 1; index >= 0; index--) _handles[index].Dispose();",
        "_handles.Clear();",
    )
    enumerate_directories = require_ordered(
        "ImmutableArray<string> EnumerateDirectories",
        "ThrowIfDisposed();",
        "var informationClass = FileInformationClass.FileFullDirectoryRestartInfo;",
        "if (!GetFileInformationByHandleEx(_extensionRootHandle, informationClass, buffer, (uint)buffer.Length))",
        "if (error == ErrorNoMoreFiles) break;",
        "throw new IOException(",
        "informationClass = FileInformationClass.FileFullDirectoryInfo;",
        "ReadDirectoryNames(buffer, names);",
        "names.Sort(StringComparer.Ordinal);",
        "return [.. names];",
    )
    if "_volumeRootHandle" in enumerate_directories:
        issues.append("EnumerateDirectories must not enumerate the drive root")
    if re.findall(r"GetFileInformationByHandleEx\(([^,]+),", enumerate_directories) != ["_extensionRootHandle"]:
        issues.append("EnumerateDirectories must enumerate only _extensionRootHandle")
    require_ordered(
        "ValidatedPath ValidateWithinRoot",
        "ThrowIfDisposed();",
        "var rootFullPath = GetFinalPath(_extensionRootHandle).FullPath;",
        "return Validate(handle, directory, parentFullPath, rootFullPath, _volumeRootHandle);",
    )
    open_directory = require_ordered(
        "DirectoryHandle OpenDirectory",
        "ThrowIfDisposed();",
        "if (!ExtensionPaths.IsSegment(folder)) throw new InvalidDataException(",
        "var handle = OpenHandle(CombineHandlePath(HandlePath, folder), "
        "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
        "var validated = ValidateWithinRoot(handle, directory: true, FullPath);",
        "return new(this, handle, validated.HandlePath, validated.FullPath);",
        "handle.Dispose();",
        "throw;",
    )
    if open_directory.count("OpenHandle(") != 1:
        issues.append("DirectoryHandle OpenDirectory must open exactly one validated directory handle")
    try:
        read_file = _nested_method_body(
            code, "internal byte[] ReadFile(string relative, int limit)")
    except AssertionError as error:
        issues.append(str(error))
    else:
        for fragment in (
            "_owner.ThrowIfDisposed();",
            "for (var index = 0; index < segments.Length - 1; index++)",
            "var directoryHandle = OpenHandle(CombineHandlePath(handlePath, segments[index]), "
            "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
            "var validated = _owner.ValidateWithinRoot(directoryHandle, directory: true, fullPath);",
            "using var file = OpenHandle(CombineHandlePath(handlePath, segments[^1]), GenericRead, FileShareRead);",
            "_owner.ValidateWithinRoot(file, directory: false, fullPath);",
            "using var stream = new FileStream(file, FileAccess.Read, bufferSize: 4096, isAsync: false);",
            "for (var index = opened.Count - 1; index >= 0; index--) opened[index].Dispose();",
        ):
            if fragment not in read_file:
                issues.append(f"DirectoryHandle.ReadFile missing: {fragment}")
        if read_file.count("_owner.ValidateWithinRoot(") != 2:
            issues.append("DirectoryHandle.ReadFile must validate every directory level and the final file")

    require_ordered(
        "ValidatedPath Validate",
        "if (!GetFileInformationByHandle(handle, out var info)) throw new IOException(",
        "var attributes = (FileAttributes)info.FileAttributes;",
        "if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(",
        "if (attributes.HasFlag(FileAttributes.Directory) != directory) throw new InvalidDataException(",
        "if (volumeRootHandle is not null) {",
        "if (!GetFileInformationByHandle(volumeRootHandle, out var volumeInfo)) throw new IOException(",
        "if (info.VolumeSerialNumber != volumeInfo.VolumeSerialNumber) throw new InvalidDataException(",
        "var final = GetFinalPath(handle);",
        "if (parentFullPath is not null && !IsWithinOrEqual(final.FullPath, parentFullPath)) "
        "throw new InvalidDataException(",
        "if (rootFullPath is not null && !IsWithinOrEqual(final.FullPath, rootFullPath)) "
        "throw new InvalidDataException(",
    )
    require_ordered(
        "SafeFileHandle OpenHandle",
        "var handle = CreateFileW(path, desiredAccess, shareMode, IntPtr.Zero, OpenExisting, "
        "FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);",
        "if (handle == new IntPtr(-1))",
        "var error = Marshal.GetLastWin32Error();",
        "return new SafeFileHandle(handle, ownsHandle: true);",
    )
    return issues


class ExtensionLifecycleTests(unittest.TestCase):
    def assert_ordered(self, code, *fragments):
        offset = 0
        for fragment in fragments:
            pos = code.find(fragment, offset)
            self.assertNotEqual(pos, -1, f"Missing or out of order: {fragment}")
            offset = pos + len(fragment)

    def test_previous_id_is_checked_before_any_candidate_rejection(self):
        check = method(READER, "ExtensionDecision Check")
        gate = "if (previous is not null && previous.Manifest.Id != expectedId) return new(null,"
        reject = "ExtensionDecision Reject(string reason) => new(previous, reason);"
        self.assertTrue(check.startswith(reject + " " + gate), "Check must reject a foreign snapshot at entry")
        self.assert_ordered(
            check,
            gate,
            "if (candidates.Count == 0) return Reject(",
            "if (candidates.Count != 1) return Reject(",
            "var folder = candidates[0];",
            "if (!ExtensionPaths.IsSegment(folder)) return Reject(",
            "using var root = ExtensionFileSystemRoot.Open(extensionRoot, trace: trace);",
            "using var directory = root.OpenDirectory(folder);",
            "var manifest = validator.ReadDataPack(directory.ReadFile(ManifestName, MaxManifestBytes), trace: trace);",
            "if (manifest.Id != expectedId) return Reject(",
            "foreach (var path in manifest.Resources)",
        )
        self.assertNotIn("return ", check.partition(gate)[0])
        self.assertEqual(check.count("ExtensionFileSystemRoot.Open("), 1)
        self.assertEqual(check.count("OpenDirectory("), 1)
        self.assertEqual(check.count("directory.ReadFile("), 2)
        self.assertNotRegex(check, r"\b(?:CheckDirectory|CheckRoot)\s*\(")
        self.assertNotRegex(check, r"(?<!\.)\bReadFile\s*\(")

    def test_failed_read_retains_materialized_data_without_reopening_previous_files(self):
        check = method(READER, "ExtensionDecision Check")
        self.assertEqual(re.findall(r"previous\??\.(\w+)", check), ["Manifest"])
        self.assertIn("ImmutableDictionary<string, ExtensionResource> Resources", READER)
        self.assertIn("ImmutableArray<string> Aliases, ImmutableDictionary<string, string> Fields", CONTRACT)
        self.assert_ordered(
            check,
            "using var root = ExtensionFileSystemRoot.Open(extensionRoot, trace: trace);",
            "using var directory = root.OpenDirectory(folder);",
            "var manifest = validator.ReadDataPack(directory.ReadFile(ManifestName, MaxManifestBytes), trace: trace);",
            "var remaining = MaxTotalResourceBytes;",
            "foreach (var path in manifest.Resources) {",
            "var bytes = directory.ReadFile(path, Math.Min(MaxResourceBytes, remaining));",
            "remaining -= bytes.Length;",
            "resources.Add(path, ExtensionManifestValidator.ReadResource(manifest, bytes, trace)); }",
            "return new(new EnabledExtension(folder, manifest, resources.ToImmutable()), null);",
            "catch (Exception error) when (error is InvalidDataException or IOException "
            "or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)",
            "return Reject(error switch",
        )
        self.assertNotRegex(check, r"\bresources\s*\.\s*Clear\s*\(")
        self.assertEqual(check.count("new EnabledExtension("), 1)

    def test_limits_are_independent_of_logchecks_fixture_sizes(self):
        # LogChecks builds its exact-limit and overflow samples from these same constants.
        limits = {
            "MaxManifestBytes": 16_384,
            "MaxCapabilities": 16,
            "MaxResources": 32,
            "MaxResourceBytes": 262_144,
            "MaxTotalResourceBytes": 1_048_576,
            "MaxEntriesPerResource": 256,
        }
        for name, expected in limits.items():
            with self.subTest(name=name):
                value = re.search(rf"const int {name} = ([0-9_* ]+);", CONTRACT)
                self.assertIsNotNone(value)
                self.assertEqual(prod(int(part) for part in value[1].split("*")), expected)

    def test_directory_and_file_checks_precede_open_and_allocation(self):
        legacy_reader = re.compile(
            r"\b(?:CheckDirectory|CheckRoot)\s*\(|"
            r"(?<!\.)\bReadFile\s*\(|"
            r"\bFile\.(?:GetAttributes|Open|OpenRead|OpenHandle|ReadAllBytes|ReadAllText|Exists)\b|"
            r"\bDirectory\.(?:EnumerateDirectories|EnumerateFiles|GetDirectories|GetFiles|Exists)\b|"
            r"\b(?:FileInfo|DirectoryInfo|FileSystemWatcher)\b|"
            r"\bnew\s+FileStream\s*\(")
        self.assertIsNone(
            legacy_reader.search(READER),
            "ExtensionPackageReader must not fall back to the old path-based file access")

        validate_root = method(FILESYSTEM, "string ValidateRootPath")
        self.assert_ordered(
            validate_root,
            "!Path.IsPathFullyQualified(root) || root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':'",
            "(root[2] != Path.DirectorySeparatorChar && root[2] != Path.AltDirectorySeparatorChar)",
            "root.IndexOf(':', 2) >= 0",
            "var fullPath = Path.GetFullPath(root);",
            "fullPath.Length < 3 || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':'",
            "fullPath[2] != Path.DirectorySeparatorChar",
            "fullPath.IndexOf(':', 2) >= 0",
            "return Path.TrimEndingDirectorySeparator(fullPath);",
        )

        self.assertEqual(_csharp_uint_mask(FILESYSTEM, "FileListDirectory"), 0x0001)
        self.assertEqual(_csharp_uint_mask(FILESYSTEM, "FileReadAttributes"), 0x0080)
        self.assertEqual(_csharp_uint_mask(FILESYSTEM, "Synchronize"), 0x00100000)
        self.assertEqual(
            _csharp_uint_mask(FILESYSTEM, "DirectoryValidationAccess"),
            0x0080 | 0x00100000,
        )
        self.assertEqual(
            _csharp_uint_mask(FILESYSTEM, "DirectoryEnumerationAccess"),
            0x0001 | 0x0080 | 0x00100000,
        )

        open_root = method(FILESYSTEM, "ExtensionFileSystemRoot Open")
        self.assert_ordered(
            open_root,
            "if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(",
            "var fullPath = ValidateRootPath(root);",
            "var drive = Path.GetPathRoot(fullPath);",
            "if (string.IsNullOrEmpty(drive)) throw new InvalidDataException(",
            "var handles = new List<SafeFileHandle>();",
            "var segments = fullPath[drive.Length..].Split(",
            "StringSplitOptions.RemoveEmptyEntries);",
            "var volumeRootHandle = OpenHandle(drive, segments.Length == 0 ? DirectoryEnumerationAccess : "
            "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
            "handles.Add(volumeRootHandle);",
            "var validated = Validate(volumeRootHandle, directory: true, parentFullPath: null, rootFullPath: null);",
            "var extensionRootHandle = volumeRootHandle;",
            "for (var index = 0; index < segments.Length; index++)",
            "var isExtensionRoot = index == segments.Length - 1;",
            "var childHandle = OpenHandle(CombineHandlePath(validated.HandlePath, segments[index]), "
            "isExtensionRoot ? DirectoryEnumerationAccess : DirectoryValidationAccess, "
            "FileShareRead | FileShareWrite);",
            "handles.Add(childHandle);",
            "validated = Validate(childHandle, directory: true, validated.FullPath, rootFullPath: null, "
            "volumeRootHandle: volumeRootHandle);",
            "if (isExtensionRoot) extensionRootHandle = childHandle;",
            "return new(handles, volumeRootHandle, extensionRootHandle, validated, scanToken, trace);",
            "for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();",
        )
        self.assertEqual(open_root.count("OpenHandle("), 2)
        self.assertEqual(open_root.count("Validate("), 2)
        self.assertIn(
            "var volumeRootHandle = OpenHandle(drive, segments.Length == 0 ? DirectoryEnumerationAccess : "
            "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
            open_root,
        )
        self.assertIn(
            "var childHandle = OpenHandle(CombineHandlePath(validated.HandlePath, segments[index]), "
            "isExtensionRoot ? DirectoryEnumerationAccess : DirectoryValidationAccess, "
            "FileShareRead | FileShareWrite);",
            open_root,
        )
        self.assertNotIn("Path.Combine", open_root)
        self.assertNotIn("new(handles, volumeRootHandle, volumeRootHandle", open_root)

        self.assertIn("private readonly SafeFileHandle _volumeRootHandle;", FILESYSTEM)
        self.assertIn("private readonly SafeFileHandle _extensionRootHandle;", FILESYSTEM)
        self.assertNotRegex(FILESYSTEM, r"\b_rootHandle\b")
        constructor = method(FILESYSTEM, "ExtensionFileSystemRoot")
        self.assert_ordered(
            constructor,
            "_volumeRootHandle = volumeRootHandle;",
            "_extensionRootHandle = extensionRootHandle;",
            "HandlePath = path.HandlePath;",
            "FullPath = path.FullPath;",
        )

        enumerate_directories = method(FILESYSTEM, "ImmutableArray<string> EnumerateDirectories")
        self.assert_ordered(
            enumerate_directories,
            "ThrowIfDisposed();",
            "var informationClass = FileInformationClass.FileFullDirectoryRestartInfo;",
            "if (!GetFileInformationByHandleEx(_extensionRootHandle, informationClass, buffer, (uint)buffer.Length))",
            "if (error == ErrorNoMoreFiles) break;",
            "throw new IOException(",
            "informationClass = FileInformationClass.FileFullDirectoryInfo;",
            "ReadDirectoryNames(buffer, names);",
            "names.Sort(StringComparer.Ordinal);",
            "return [.. names];",
        )
        self.assertEqual(
            re.findall(r"GetFileInformationByHandleEx\(([^,]+),", enumerate_directories),
            ["_extensionRootHandle"],
        )
        self.assertNotIn("Directory.Enumerate", enumerate_directories)
        self.assertNotIn("SearchOption", enumerate_directories)
        self.assertNotIn("_volumeRootHandle", enumerate_directories)

        read_names = method(FILESYSTEM, "void ReadDirectoryNames")
        self.assert_ordered(
            read_names,
            "if (offset > buffer.Length - DirectoryEntryFixedSize) throw new InvalidDataException(",
            "if ((nameLength & 1) != 0 || nameLength > int.MaxValue - DirectoryEntryFixedSize || "
            "(long)offset + DirectoryEntryFixedSize + nameLength > buffer.Length) throw new InvalidDataException(",
            "if (name.Contains('\\0')) throw new InvalidDataException(",
            'if (name is not "." and not ".." && attributes.HasFlag(FileAttributes.Directory)) {',
            "if (names.Count >= ExtensionContract.MaxCandidateDirectories) throw new InvalidDataException(",
            "names.Add(name);",
            "if (next == 0) break;",
            "if (next < DirectoryEntryFixedSize || (long)offset + next > buffer.Length) "
            "throw new InvalidDataException(",
            "offset += (int)next;",
        )

        open_directory = method(FILESYSTEM, "DirectoryHandle OpenDirectory")
        self.assert_ordered(
            open_directory,
            "ThrowIfDisposed();",
            "if (!ExtensionPaths.IsSegment(folder)) throw new InvalidDataException(",
            "var handle = OpenHandle(CombineHandlePath(HandlePath, folder), "
            "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
            "var validated = ValidateWithinRoot(handle, directory: true, FullPath);",
            "return new(this, handle, validated.HandlePath, validated.FullPath);",
            "handle.Dispose();",
            "throw;",
        )
        self.assertEqual(open_directory.count("OpenHandle("), 1)
        self.assertEqual(open_directory.count("ValidateWithinRoot("), 1)
        self.assertNotIn("Path.Combine", open_directory)

        validate_within_root = method(FILESYSTEM, "ValidatedPath ValidateWithinRoot")
        self.assert_ordered(
            validate_within_root,
            "ThrowIfDisposed();",
            "var rootFullPath = GetFinalPath(_extensionRootHandle).FullPath;",
            "return Validate(handle, directory, parentFullPath, rootFullPath, _volumeRootHandle);",
        )

        read_file = _nested_method_body(
            FILESYSTEM, "internal byte[] ReadFile(string relative, int limit)")
        self.assert_ordered(
            read_file,
            "if (_disposed) throw new ObjectDisposedException(nameof(DirectoryHandle));",
            "_owner.ThrowIfDisposed();",
            "var segments = relative.Split('/');",
            "if (segments.Length == 0 || segments.Any(segment => !ExtensionPaths.IsSegment(segment))) "
            "throw new InvalidDataException(",
            "var opened = new List<SafeFileHandle>();",
            "var handlePath = _handlePath;",
            "var fullPath = _fullPath;",
            "for (var index = 0; index < segments.Length - 1; index++)",
            "var directoryHandle = OpenHandle(CombineHandlePath(handlePath, segments[index]), "
            "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
            "opened.Add(directoryHandle);",
            "var validated = _owner.ValidateWithinRoot(directoryHandle, directory: true, fullPath);",
            "handlePath = validated.HandlePath;",
            "fullPath = validated.FullPath;",
            "using var file = OpenHandle(CombineHandlePath(handlePath, segments[^1]), "
            "GenericRead, FileShareRead);",
            "_owner.ValidateWithinRoot(file, directory: false, fullPath);",
            "using var stream = new FileStream(file, FileAccess.Read, bufferSize: 4096, isAsync: false);",
            "var length = stream.Length;",
            "if (length <= 0 || length > limit) throw new InvalidDataException(",
            "var bytes = new byte[(int)length];",
            "stream.ReadExactly(bytes);",
            "if (stream.Length != length) throw new IOException(",
            "return bytes;",
            "for (var index = opened.Count - 1; index >= 0; index--) opened[index].Dispose();",
        )
        self.assertEqual(read_file.count("OpenHandle("), 2)
        self.assertEqual(read_file.count("_owner.ValidateWithinRoot("), 2)
        self.assertNotIn("Path.Combine", read_file)

        validate = method(FILESYSTEM, "ValidatedPath Validate")
        self.assert_ordered(
            validate,
            "if (!GetFileInformationByHandle(handle, out var info)) throw new IOException(",
            "var attributes = (FileAttributes)info.FileAttributes;",
            "if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(",
            "if (attributes.HasFlag(FileAttributes.Directory) != directory) throw new InvalidDataException(",
            "if (volumeRootHandle is not null) {",
            "if (!GetFileInformationByHandle(volumeRootHandle, out var volumeInfo)) throw new IOException(",
            "if (info.VolumeSerialNumber != volumeInfo.VolumeSerialNumber) "
            "throw new InvalidDataException(",
            "var final = GetFinalPath(handle);",
            "if (parentFullPath is not null && !IsWithinOrEqual(final.FullPath, parentFullPath)) "
            "throw new InvalidDataException(",
            "if (rootFullPath is not null && !IsWithinOrEqual(final.FullPath, rootFullPath)) "
            "throw new InvalidDataException(",
            "return final;",
        )

        get_final = method(FILESYSTEM, "ValidatedPath GetFinalPath")
        self.assert_ordered(
            get_final,
            "for (var capacity = 512; capacity <= 65536; capacity *= 2)",
            "var length = GetFinalPathNameByHandleW(handle, buffer, (uint)capacity, 0);",
            "if (length == 0) throw new IOException(",
            "if (length < capacity)",
            "var handlePath = buffer.ToString();",
            "var fullPath = NormalizeFinalPath(handlePath);",
            "return new(handlePath, fullPath);",
            "throw new IOException(",
        )

        normalize = method(FILESYSTEM, "string NormalizeFinalPath")
        self.assert_ordered(
            normalize,
            r'handlePath.Length < 7 || !handlePath.StartsWith(@"\\?\", StringComparison.Ordinal)',
            "!char.IsAsciiLetter(handlePath[4]) || handlePath[5] != ':'",
            "handlePath[6] != Path.DirectorySeparatorChar || handlePath.IndexOf(':', 6) >= 0",
            "var fullPath = handlePath[4..];",
            "!Path.IsPathFullyQualified(fullPath) || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':'",
            "return Path.TrimEndingDirectorySeparator(fullPath);",
        )

        within = method(FILESYSTEM, "bool IsWithinOrEqual")
        self.assert_ordered(
            within,
            "var candidateTrimmed = Path.TrimEndingDirectorySeparator(candidate);",
            "var parentTrimmed = Path.TrimEndingDirectorySeparator(parent);",
            "if (string.Equals(candidateTrimmed, parentTrimmed, StringComparison.OrdinalIgnoreCase)) return true;",
            "var prefix = parentTrimmed.EndsWith(Path.DirectorySeparatorChar) ? "
            "parentTrimmed : parentTrimmed + Path.DirectorySeparatorChar;",
            "return candidateTrimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);",
        )

        self.assertIn("private const uint FileFlagBackupSemantics = 0x02000000;", FILESYSTEM)
        self.assertIn("private const uint FileFlagOpenReparsePoint = 0x00200000;", FILESYSTEM)
        self.assertIn("private const uint OpenExisting = 3;", FILESYSTEM)
        open_handle = method(FILESYSTEM, "SafeFileHandle OpenHandle")
        self.assert_ordered(
            open_handle,
            "var handle = CreateFileW(path, desiredAccess, shareMode, IntPtr.Zero, OpenExisting, "
            "FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);",
            "if (handle == new IntPtr(-1))",
            "var error = Marshal.GetLastWin32Error();",
            "2 => new FileNotFoundException(",
            "3 => new DirectoryNotFoundException(",
            "5 => new UnauthorizedAccessException(",
            "_ => new IOException(",
            "return new SafeFileHandle(handle, ownsHandle: true);",
        )
        legacy_filesystem = re.compile(
            r"\b(?:CheckDirectory|CheckRoot)\s*\(|"
            r"\bFile\.(?:GetAttributes|Open|OpenRead|OpenHandle|ReadAllBytes|ReadAllText|Exists)\b|"
            r"\bDirectory\.(?:EnumerateDirectories|EnumerateFiles|GetDirectories|GetFiles|Exists)\b|"
            r"\b(?:FileInfo|DirectoryInfo|FileSystemWatcher)\b|"
            r"\bnew\s+FileStream\s*\((?!\s*file\b)")
        self.assertIsNone(
            legacy_filesystem.search(FILESYSTEM),
            "ExtensionFileSystem must not fall back to path-based file access")

    def test_extension_file_system_handle_boundaries_reject_regressions(self):
        self.assertEqual(extension_file_system_issues(FILESYSTEM), [])

        def reject_variant(name, variant):
            self.assertNotEqual(variant, FILESYSTEM, name)
            with self.subTest(variant=name):
                self.assertTrue(extension_file_system_issues(variant), f"{name} must be rejected")

        def reject(name, old, new):
            self.assertEqual(FILESYSTEM.count(old), 1, f"{name}: {old}")
            variant = FILESYSTEM.replace(old, new, 1)
            reject_variant(name, variant)

        reject(
            "dropped-file-list-directory",
            "private const uint DirectoryEnumerationAccess = FileListDirectory | DirectoryValidationAccess;",
            "private const uint DirectoryEnumerationAccess = DirectoryValidationAccess;",
        )
        reject(
            "extension-root-validation-access",
            "isExtensionRoot ? DirectoryEnumerationAccess : DirectoryValidationAccess",
            "DirectoryValidationAccess",
        )
        reject(
            "drive-root-extension-root-validation-access",
            "segments.Length == 0 ? DirectoryEnumerationAccess : DirectoryValidationAccess",
            "DirectoryValidationAccess",
        )
        only_volume_root = FILESYSTEM.replace(
            "var volumeRootHandle = OpenHandle(drive, segments.Length == 0 ? DirectoryEnumerationAccess : "
            "DirectoryValidationAccess, FileShareRead | FileShareWrite);",
            "var volumeRootHandle = OpenHandle(drive, DirectoryEnumerationAccess, "
            "FileShareRead | FileShareWrite);",
            1,
        ).replace(
            "isExtensionRoot ? DirectoryEnumerationAccess : DirectoryValidationAccess",
            "DirectoryValidationAccess",
            1,
        )
        reject_variant("only-volume-root-has-enumeration-access", only_volume_root)
        attribute_enumeration = FILESYSTEM.replace(
            "if (!GetFileInformationByHandleEx(_extensionRootHandle, informationClass, buffer, "
            "(uint)buffer.Length))",
            "using var attributeHandle = OpenHandle(FullPath, DirectoryValidationAccess, "
            "FileShareRead | FileShareWrite);\n"
            "            if (!GetFileInformationByHandleEx(attributeHandle, informationClass, buffer, "
            "(uint)buffer.Length))",
            1,
        )
        reject_variant("enumerating-attribute-only-handle", attribute_enumeration)
        reject(
            "dropped-extension-root-anchor",
            "if (isExtensionRoot) extensionRootHandle = childHandle;",
            "",
        )
        reject(
            "dropped-extension-root-ownership",
            "_extensionRootHandle = extensionRootHandle;",
            "",
        )
        reject(
            "dropped-volume-root-ownership",
            "handles.Add(volumeRootHandle);",
            "",
        )
        reject(
            "dropped-extension-path-ownership",
            "handles.Add(childHandle);",
            "",
        )
        reject(
            "ambiguous-root-handle",
            "private readonly SafeFileHandle _extensionRootHandle;",
            "private readonly SafeFileHandle _rootHandle;",
        )
        reject(
            "drive-root-enumeration",
            "GetFileInformationByHandleEx(_extensionRootHandle, informationClass, buffer, (uint)buffer.Length)",
            "GetFileInformationByHandleEx(_volumeRootHandle, informationClass, buffer, (uint)buffer.Length)",
        )
        reject(
            "volume-root-passed-as-extension-root",
            "return new(handles, volumeRootHandle, extensionRootHandle, validated, scanToken, trace);",
            "return new(handles, volumeRootHandle, volumeRootHandle, validated, scanToken, trace);",
        )
        reject(
            "drive-root-root-validation",
            "var rootFullPath = GetFinalPath(_extensionRootHandle).FullPath;",
            "var rootFullPath = GetFinalPath(_volumeRootHandle).FullPath;",
        )
        reject(
            "missing-ancestor-validation",
            "validated = Validate(childHandle, directory: true, validated.FullPath, rootFullPath: null,\n"
            "                    volumeRootHandle: volumeRootHandle);",
            "validated = GetFinalPath(childHandle);",
        )
        reject(
            "missing-per-level-parent-boundary",
            "validated = Validate(childHandle, directory: true, validated.FullPath, rootFullPath: null,\n"
            "                    volumeRootHandle: volumeRootHandle);",
            "validated = Validate(childHandle, directory: true, null, rootFullPath: null,\n"
            "                    volumeRootHandle: volumeRootHandle);",
        )
        reject(
            "missing-per-level-volume-check",
            "volumeRootHandle: volumeRootHandle);",
            "volumeRootHandle: null);",
        )
        reject(
            "missing-volume-root-validation",
            "var validated = Validate(volumeRootHandle, directory: true, parentFullPath: null, "
            "rootFullPath: null);",
            "var validated = GetFinalPath(volumeRootHandle);",
        )
        reject(
            "reparse-point-check-dropped",
            "if ((attributes & FileAttributes.ReparsePoint) != 0)",
            "if (false)",
        )
        reject(
            "missing-subdirectory-validation",
            "var validated = _owner.ValidateWithinRoot(directoryHandle, directory: true, fullPath);",
            "var validated = GetFinalPath(directoryHandle);",
        )
        reject(
            "missing-file-validation",
            "_owner.ValidateWithinRoot(file, directory: false, fullPath);",
            "",
        )
        reject(
            "missing-root-boundary",
            "return Validate(handle, directory, parentFullPath, rootFullPath, _volumeRootHandle);",
            "return Validate(handle, directory, parentFullPath, null, _volumeRootHandle);",
        )
        reject(
            "missing-volume-validation",
            "if (volumeRootHandle is not null)",
            "if (volumeRootHandle is null)",
        )
        reject(
            "old-path-enumeration",
            "return [.. names];",
            "return [.. Directory.EnumerateDirectories(FullPath)];",
        )
        reject(
            "old-path-file-read",
            "_owner.ValidateWithinRoot(file, directory: false, fullPath);",
            "File.GetAttributes(fullPath);",
        )
        reject(
            "directory-info-path-fallback",
            "return [.. names];",
            "return [.. new DirectoryInfo(FullPath).EnumerateDirectories().Select(entry => entry.Name)];",
        )
        reject(
            "file-open-read-path-fallback",
            "using var file = OpenHandle(CombineHandlePath(handlePath, segments[^1]),\n"
            "                    GenericRead, FileShareRead);",
            "using var file = File.OpenRead(CombineHandlePath(handlePath, segments[^1]));",
        )
        reject(
            "open-directory-missing-segment-guard",
            'if (!ExtensionPaths.IsSegment(folder))\n'
            '            throw new InvalidDataException("扩展包目录名无效。");',
            "",
        )
        reject(
            "open-directory-path-combine",
            "CombineHandlePath(HandlePath, folder)",
            "Path.Combine(HandlePath, folder)",
        )

    def test_discovery_is_direct_and_rejects_each_bad_candidate(self):
        discover = method(READER, "ExtensionDiscoveryResult Discover")
        self.assert_ordered(
            discover,
            "using var root = ExtensionFileSystemRoot.Open(extensionRoot, scanToken, trace);",
            "var candidates = ImmutableArray.CreateBuilder<ExtensionCandidateReport>();",
            "foreach (var folder in root.EnumerateDirectories())",
            "if (string.IsNullOrEmpty(folder)) continue;",
            "ExtensionPaths.IsSegment(folder)",
            "? ReadCandidate(root, folder)",
            "new ExtensionCandidateReport(folder, null, null, \"扩展包目录名无效。\")",
            "return new(candidates.ToImmutable(), null);",
            "catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException",
            "return new([], Describe(error));",
        )
        self.assertEqual(discover.count("EnumerateDirectories("), 1)
        self.assertNotIn("Directory.Enumerate", discover)
        self.assertNotIn("SearchOption", discover)
        self.assertNotIn("AllDirectories", discover)

        read = method(READER, "ExtensionCandidateReport ReadCandidate")
        self.assert_ordered(
            read,
            "using var directory = root.OpenDirectory(folder);",
            "var parsed = validator.ReadDataPackCandidate(directory.ReadFile(ManifestName, MaxManifestBytes), trace);",
            "stableId = parsed.StableId;",
            "if (parsed.Manifest is null)",
            'return new(folder, null, null, parsed.Failure ?? "候选扩展未通过校验。", stableId);',
            "manifest = parsed.Manifest;",
            "foreach (var path in manifest.Resources) {",
            "var bytes = directory.ReadFile(path, Math.Min(MaxResourceBytes, remaining));",
            "remaining -= bytes.Length;",
            "resources.Add(path, ExtensionManifestValidator.ReadResource(manifest, bytes, trace));",
            "return new(folder, manifest, new EnabledExtension(folder, manifest, resources.ToImmutable()), null, stableId);",
            "catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException",
            "return new(folder, manifest, null, Describe(error), stableId ?? manifest?.Id);",
        )
        self.assertEqual(read.count("OpenDirectory("), 1)
        self.assertEqual(read.count("directory.ReadFile("), 2)
        self.assertNotRegex(read, r"\b(?:CheckDirectory|CheckRoot)\s*\(")
        self.assertNotRegex(read, r"(?<!\.)\bReadFile\s*\(")

    def test_extension_file_system_win32_imports_are_whitelisted(self):
        imports = _dll_imports(FILESYSTEM)
        self.assertEqual(
            imports,
            [
                ("kernel32.dll", ", CharSet = CharSet.Unicode, SetLastError = true", "CreateFileW"),
                ("kernel32.dll", ", SetLastError = true", "GetFileInformationByHandle"),
                ("kernel32.dll", ", SetLastError = true", "GetFileInformationByHandleEx"),
                ("kernel32.dll", ", CharSet = CharSet.Unicode, SetLastError = true", "GetFinalPathNameByHandleW"),
            ],
        )
        self.assertEqual(len(re.findall(r"\bDllImport(?:Attribute)?\b", FILESYSTEM)), 4)
        self.assertEqual(len(re.findall(r"\bextern\b", FILESYSTEM)), 4)
        self.assertNotRegex(
            FILESYSTEM,
            r"\b(?:LibraryImport(?:Attribute)?|NativeLibrary|DllImportResolver|UnmanagedCallersOnly)\b")
        for library, options, name in imports:
            self.assertEqual(library, "kernel32.dll", name)
            self.assertNotIn("EntryPoint", options, name)
        for name in ("GetFileInformationByHandle", "GetFileInformationByHandleEx"):
            self.assertRegex(
                FILESYSTEM,
                rf'\[return: MarshalAs\(UnmanagedType\.Bool\)\]\s*'
                rf'private static extern bool {name}\(',
                name,
            )

    def test_registry_snapshots_are_immutable_and_isolated_by_id(self):
        self.assertIn("ImmutableDictionary<string, EnabledExtension> Confirmed", REGISTRY)
        self.assertIn("ImmutableDictionary<string, string> Failures", REGISTRY)
        self.assertIn("ImmutableArray<ExtensionCandidateReport> Candidates", REGISTRY)
        self.assertIn("Confirmed.TryGetValue(extensionId, out var snapshot)", REGISTRY)
        self.assertIn("string? Failure, string? StableId = null", READER)
        self.assertIn("internal string? ExtensionId => Manifest?.Id ?? StableId;", READER)

        scan = method(REGISTRY, "ExtensionRegistrySnapshot Scan")
        self.assert_ordered(
            scan,
            "lock (_gate)",
            "scanToken.ThrowIfCancellationRequested();",
            "var discovery = reader.Discover(scanToken);",
            "var confirmed = _snapshot.Confirmed.ToBuilder();",
            "var failures = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);",
            "if (discovery.Failure is not null)",
            "foreach (var extensionId in _snapshot.Confirmed.Keys) failures[extensionId] = discovery.Failure;",
            "_snapshot = new(confirmed.ToImmutable(), failures.ToImmutable(), discovery.Candidates, discovery.Failure);",
            "var grouped = discovery.Candidates",
            ".GroupBy(candidate => candidate.ExtensionId!, StringComparer.Ordinal)",
            "if (candidates.Length != 1)",
            "snapshot.Manifest.Id == extensionId && snapshot.Manifest.Kind == ExtensionKind.DataPack",
            "confirmed[extensionId] = snapshot;",
            "failures[extensionId] = candidate.Failure ?? \"候选扩展未通过校验。\";",
            "if (!grouped.ContainsKey(extensionId))",
            "failures[extensionId] = \"未发现该扩展 ID 的候选包，保留上次确认的快照。\";",
            "_snapshot = new(confirmed.ToImmutable(), failures.ToImmutable(), discovery.Candidates, null);",
            "return _snapshot;",
        )
        self.assertNotIn("confirmed.Remove", scan)
        self.assertNotIn("confirmed.Clear", scan)
        self.assertEqual(scan.count("confirmed ="), 1)

        check = method(REGISTRY, "ExtensionDecision Check")
        self.assert_ordered(
            check,
            "lock (_gate)",
            "if (!ExtensionManifestValidator.IsIdentifier(expectedId))",
            "var previous = _snapshot.Confirmed.GetValueOrDefault(expectedId);",
            "var decision = reader.Check(expectedId, candidates, previous);",
            "snapshot.Manifest.Id == expectedId && snapshot.Manifest.Kind == ExtensionKind.DataPack",
            "confirmed[expectedId] = snapshot;",
            "failures.Remove(expectedId);",
            "else if (decision.Failure is not null)",
            "failures[expectedId] = decision.Failure;",
            "_snapshot = _snapshot with",
            "return decision;",
        )
        self.assertNotRegex(check, r"\b(?:previous|decision)\s*\.\s*(?:Manifest|Resources)")
        self.assertNotRegex(check, r"\bconfirmed\s*\.\s*(?:Remove|Clear)\s*\(")
        self.assertEqual(check.count("confirmed ="), 1)

    def test_scan_budget_and_cancellation_reach_io_and_publication(self):
        self.assertIn("MaxCandidateDirectories = 64;", (MODULE / "ExtensionManifest.cs").read_text(encoding="utf-8-sig"))
        self.assertIn("scanToken.ThrowIfCancellationRequested();", method(FILESYSTEM, "ExtensionFileSystemRoot Open"))
        self.assertIn("_scanToken.ThrowIfCancellationRequested();", method(FILESYSTEM, "void ThrowIfDisposed"))
        self.assertIn("while (true) { _scanToken.ThrowIfCancellationRequested(); if (!GetFileInformationByHandleEx",
                      method(FILESYSTEM, "ImmutableArray<string> EnumerateDirectories"))
        read = _nested_method_body(FILESYSTEM, "internal byte[] ReadFile(string relative, int limit)")
        self.assertIn("_owner.ThrowIfDisposed(); stream.ReadExactly(bytes); _owner.ThrowIfDisposed();", read)
        scan = method(REGISTRY, "ExtensionRegistrySnapshot Scan")
        self.assertEqual(scan.count("scanToken.ThrowIfCancellationRequested(); _snapshot ="), 3)
        discover = method(READER, "ExtensionDiscoveryResult Discover")
        self.assertIn("foreach (var folder in root.EnumerateDirectories()) { scanToken.ThrowIfCancellationRequested();", discover)
        self.assertIn("scanToken.ThrowIfCancellationRequested(); return new(candidates.ToImmutable(), null);", discover)

    def test_retained_snapshots_cannot_grow_unbounded_across_scans(self):
        self.assertIn("MaxRetainedSnapshots = 64;", (MODULE / "ExtensionManifest.cs").read_text(encoding="utf-8-sig"))
        scan = method(REGISTRY, "ExtensionRegistrySnapshot Scan")
        self.assert_ordered(scan,
            "if (!confirmed.ContainsKey(extensionId) && confirmed.Count >= ExtensionContract.MaxRetainedSnapshots)",
            "scanToken.ThrowIfCancellationRequested();",
            "_snapshot = new(_snapshot.Confirmed, retainedFailures, discovery.Candidates, limit);",
            "return _snapshot;",
            "confirmed[extensionId] = snapshot;")
        check = method(REGISTRY, "ExtensionDecision Check")
        self.assert_ordered(check,
            "if (previous is null && _snapshot.Confirmed.Count >= ExtensionContract.MaxRetainedSnapshots)",
            "return new(null,", "var decision = reader.Check(expectedId, candidates, previous);")
        self.assert_ordered(check, "decision.Failure is not null",
            "previous is not null || failures.ContainsKey(expectedId) ||",
            "failures.Keys.Count(id => !confirmed.ContainsKey(id)) < ExtensionContract.MaxCandidateDirectories",
            "failures[expectedId] = decision.Failure;")

    def test_candidate_service_has_no_io_code_loading_or_background_update_paths(self):
        forbidden = re.compile(
            r"\b(?:File|Directory|FileInfo|DirectoryInfo|FileStream|Process|ProcessStartInfo|Assembly|"
            r"AssemblyLoadContext|Activator|NativeLibrary|DllImport|LibraryImport|HttpClient|WebClient|"
            r"WebRequest|Socket|Timer|Task|Thread|PeriodicTimer|Refresh|Install|Uninstall|Enable|Activate|"
            r"Load|Start|Watch|Schedule)\b")
        self.assertNotRegex(REGISTRY, forbidden)

    def test_candidate_rejections_keep_stable_id_and_specific_reason(self):
        self.assertIn(
            "internal sealed record ExtensionDataPackRead(ExtensionManifest? Manifest, string? StableId, string? Failure);",
            VALIDATOR)
        parse = method(VALIDATOR, "ExtensionManifest ReadDataPack")
        self.assertTrue(parse.startswith(
            "Require(utf8.Length is > 0 and <= MaxManifestBytes, \"扩展清单为空或超过大小限制。\"); "
            "return ReadJson<ExtensionManifest>(utf8, 4, \"扩展清单\", root => {"))
        self.assert_ordered(
            parse,
            'Require(root.ValueKind == JsonValueKind.Object, "扩展清单必须是对象。");',
            "CaptureIdentifier(root, captureId, trace);",
            'var fields = new HashSet<string>(StringComparer.Ordinal);',
            "foreach (var property in root.EnumerateObject())",
            'Require(Text(root, "kind") == "data-pack",',
            'var manifest = new ExtensionManifest(ExtensionKind.DataPack, Text(root, "id"),',
            'ReadVersion(root, "packageVersion"), contractMajor, ReadVersion(root, "minimumHostVersion"),',
            'Strings(root, "resources", MaxResources));',
            "return Validate(manifest);",
        )
        self.assertNotIn("captureId?.Invoke(manifest.Id);", parse)
        capture = method(VALIDATOR, "void CaptureIdentifier")
        capture_flow = method(
            read_csharp(MODULE / "ExtensionManifestValidator.cs", keep_literals=False),
            "void CaptureIdentifier",
        )
        self.assertEqual(capture_identifier_issues(capture_flow), [],
                         "CaptureIdentifier must keep a single guarded post-loop callback.")
        self.assertEqual(capture.count("return;"), 3)
        self.assert_ordered(
            capture,
            "try {",
            "string? stableId = null;",
            "foreach (var property in root.EnumerateObject())",
            'if (property.Name != "id") continue;',
            "if (stableId is not null || property.Value.ValueKind != JsonValueKind.String) return;",
            "stableId = property.Value.GetString();",
            "catch (InvalidOperationException) { if (trace is not null) trace.Report(ExtensionTraceStage.CaptureIdentifier); return; }",
        )
        candidate = method(VALIDATOR, "ExtensionDataPackRead ReadDataPackCandidate")
        self.assert_ordered(
            candidate,
            "string? stableId = null;",
            "var manifest = ReadDataPack(utf8, id =>",
            "if (IsIdentifier(id)) stableId = id;",
            "return new(manifest, stableId, null);",
            "catch (InvalidDataException error)",
            "return new(null, stableId, error.Message);",
        )
        scan = method(REGISTRY, "ExtensionRegistrySnapshot Scan")
        self.assert_ordered(
            scan,
            "grouped = discovery.Candidates",
            "candidate => candidate.ExtensionId!, StringComparer.Ordinal",
            "failures[extensionId] = candidate.Failure ?? \"候选扩展未通过校验。\";",
            "if (!grouped.ContainsKey(extensionId))",
        )

    def test_capture_identifier_guard_rejects_early_or_aliased_callbacks(self):
        validator_flow = read_csharp(MODULE / "ExtensionManifestValidator.cs", keep_literals=False)
        capture = method(validator_flow, "void CaptureIdentifier")
        self.assertEqual(capture_identifier_issues(capture), [])

        top_level = statements(capture)
        try_body = statements(_balanced_block(top_level[1]))
        invoke = try_body[2]
        for name, replacement in {
            "braced-callback":
                "if (stableId is not null && IsIdentifier(stableId)) { captureId(stableId); }",
            "multiline-braced-callback":
                "if (stableId is not null && IsIdentifier(stableId)) {\n"
                "    captureId(stableId);\n"
                "}",
            "reordered-condition":
                "if (IsIdentifier(stableId) && stableId is not null) captureId(stableId);",
            "parenthesized-condition":
                "if ((stableId is not null) && (IsIdentifier(stableId))) captureId(stableId);",
            "reordered-braced-multiline":
                "if (IsIdentifier(stableId) && stableId is not null) {\n"
                "    captureId(stableId);\n"
                "}",
            "fully-parenthesized-condition":
                "if (((stableId is not null) && (IsIdentifier(stableId)))) "
                "captureId(stableId);",
            "reordered-fully-parenthesized-condition":
                "if (((IsIdentifier(stableId)) && ((stableId is not null)))) "
                "captureId(stableId);",
        }.items():
            with self.subTest(equivalent=name):
                variant = capture.replace(invoke, replacement, 1)
                self.assertEqual(capture_identifier_issues(variant), [], name)

        null_guard = "if (captureId is null) return;"
        for name, replacement in {
            "braced-null-guard": "if (captureId is null) { return; }",
            "parenthesized-null-guard": "if ((captureId is null)) { return; }",
            "multiline-braced-null-guard":
                "if (captureId is null) {\n    return;\n}",
        }.items():
            with self.subTest(equivalent=name):
                variant = capture.replace(null_guard, replacement, 1)
                self.assertNotEqual(variant, capture)
                self.assertEqual(capture_identifier_issues(variant), [], name)

        for name, replacement in {
            "unconditional-invoke": "captureId(stableId);",
            "missing-null-check": "if (IsIdentifier(stableId)) captureId(stableId);",
            "missing-valid-check": "if (stableId is not null) captureId(stableId);",
            "duplicate-invoke":
                "if (stableId is not null && IsIdentifier(stableId)) "
                "{ captureId(stableId); captureId(stableId); }",
        }.items():
            with self.subTest(rejected=name):
                variant = capture.replace(invoke, replacement, 1)
                self.assertNotEqual(variant, capture)
                self.assertTrue(capture_identifier_issues(variant), name)

        duplicate_gate = (
            "if (stableId is not null || property.Value.ValueKind != JsonValueKind.String) return;"
        )
        early = capture.replace(duplicate_gate, "captureId(stableId); " + duplicate_gate, 1)
        self.assertNotEqual(early, capture)
        self.assertTrue(capture_identifier_issues(early))

        aliased = capture.replace(
            invoke,
            "Action<string> emit = captureId; "
            "if (stableId is not null && IsIdentifier(stableId)) emit(stableId);",
            1,
        )
        self.assertNotEqual(aliased, capture)
        self.assertTrue(capture_identifier_issues(aliased))

        catch_block = "catch (InvalidOperationException) { if (trace is not null) trace.Report(ExtensionTraceStage.CaptureIdentifier); return; }"
        assignment = "stableId = property.Value.GetString();"
        callback_variants = {
            "catch-callback": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { captureId("duplicate"); return; }',
                1,
            ),
            "catch-alias": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { Action<string> emit = captureId; '
                'emit("duplicate"); return; }',
                1,
            ),
            "catch-local-function": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { void Emit() { captureId("duplicate"); } '
                'Emit(); return; }',
                1,
            ),
            "loop-callback": capture.replace(
                assignment,
                assignment + " captureId(stableId);",
                1,
            ),
            "loop-alias": capture.replace(
                assignment,
                assignment + " Action<string> emit = captureId; emit(stableId);",
                1,
            ),
            "unicode-lower-catch-callback": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { \\u0063aptureId("duplicate"); return; }',
                1,
            ),
            "unicode-upper-catch-callback": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { \\U00000063aptureId("duplicate"); return; }',
                1,
            ),
            "unicode-lower-catch-alias": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { '
                'Action<string> emit = \\u0063aptureId; emit("duplicate"); return; }',
                1,
            ),
            "unicode-lower-catch-delegate": capture.replace(
                catch_block,
                'catch (InvalidOperationException) { '
                'Action emit = delegate { \\u0063aptureId("duplicate"); }; emit(); return; }',
                1,
            ),
            "unicode-lower-loop-callback": capture.replace(
                assignment,
                assignment + " \\u0063aptureId(stableId);",
                1,
            ),
            "unicode-upper-loop-callback": capture.replace(
                assignment,
                assignment + " \\U00000063aptureId(stableId);",
                1,
            ),
            "unicode-lower-loop-alias": capture.replace(
                assignment,
                assignment + " Action<string> emit = \\u0063aptureId; emit(stableId);",
                1,
            ),
            "interpolated-loop-callback": capture.replace(
                assignment,
                assignment + ' _ = $"{captureId(stableId)}";',
                1,
            ),
            "unicode-guard-escape": capture.replace(
                null_guard,
                "if (\\u0063aptureId is null) return;",
                1,
            ),
            "unicode-invoke-escape": capture.replace(
                invoke,
                "if (stableId is not null && IsIdentifier(stableId)) "
                "\\u0063aptureId(stableId);",
                1,
            ),
        }
        for name, variant in callback_variants.items():
            with self.subTest(rejected=name):
                self.assertNotEqual(variant, capture)
                self.assertTrue(capture_identifier_issues(variant), name)

    def test_disk_manifest_keeps_only_supported_metadata_capabilities(self):
        self.assertEqual(method(VALIDATOR, "Require"), "if (!condition) throw new InvalidDataException(reason);")
        parse = method(VALIDATOR, "ExtensionManifest ReadDataPack")
        allowed = re.search(r"Require\(property.Name is ([^,]+),", parse)
        self.assertIsNotNone(allowed)
        self.assertCountEqual(allowed[1].split(" or "), [
            '"kind"', '"id"', '"packageVersion"', '"contractMajor"', '"minimumHostVersion"',
            '"requiredCapabilities"', '"optionalCapabilities"', '"resources"',
        ])
        self.assert_ordered(
            parse,
            "Require(utf8.Length is > 0 and <= MaxManifestBytes,",
            'Require(root.ValueKind == JsonValueKind.Object, "扩展清单必须是对象。");',
            "CaptureIdentifier(root, captureId, trace);",
            'Require(Text(root, "kind") == "data-pack",',
            'var manifest = new ExtensionManifest(ExtensionKind.DataPack, Text(root, "id"),',
            'ReadVersion(root, "packageVersion"), contractMajor, ReadVersion(root, "minimumHostVersion"),',
            "return Validate(manifest);",
        )
        self.assertNotIn("captureId?.Invoke(manifest.Id);", parse)
        validate = method(VALIDATOR, "ExtensionManifest Validate")
        for guard in (
            "Require(IsIdentifier(manifest.Id),",
            "Require(manifest.ContractMajor == Major,",
            "Require(manifest.MinimumHostVersion <= _hostVersion,",
            "var dataPack = manifest.Kind == ExtensionKind.DataPack;",
            "Require(!dataPack || !_builtInIds.Contains(manifest.Id),",
            'bool Supported(string name) => name is "script.aliases" or "script.fields" '
            '|| (!dataPack && name == "log.adapter");',
            "Require(required.All(Supported),",
            "Require(ExtensionPaths.IsResource(path) && paths.Add(path),",
            "OptionalCapabilities = optional.Where(Supported).ToImmutableArray()",
        ):
            self.assertIn(guard, validate)

    def test_validator_registers_the_supplied_built_in_ids(self):
        constructor = method(VALIDATOR, "ExtensionManifestValidator")
        self.assertIn("foreach (var manifest in builtIns) { Require(manifest.Kind == ExtensionKind.BuiltIn,", constructor)
        self.assertIn("Validate(manifest); Require(_builtInIds.Add(manifest.Id),", constructor)
        self.assertNotIn("_builtInIds.Clear(", constructor)

    def test_aliases_and_fields_share_limits_and_label_validation(self):
        resource = method(VALIDATOR, "ExtensionResource ReadResource")
        limit = "Require(aliases.Count + fields.Count < MaxEntriesPerResource"
        self.assert_ordered(
            resource,
            "Require(utf8.Length is > 0 and <= MaxResourceBytes,",
            "manifest.RequiredCapabilities.Contains(capability) || manifest.OptionalCapabilities.Contains(capability)",
            'property.Name == "aliases" && Has("script.aliases") && property.Value.ValueKind == JsonValueKind.Array',
            limit + ",",
            "aliases.Add(Label(alias));",
            'property.Name == "fields" && Has("script.fields") && property.Value.ValueKind == JsonValueKind.Object',
            limit + " && IsIdentifier(field.Name) && !fields.ContainsKey(field.Name),",
            "fields.Add(field.Name, Label(field.Value));",
            "else throw new InvalidDataException(",
            "Require(aliases.Count + fields.Count > 0,",
            "return new(aliases.ToImmutable(), fields.ToImmutable());",
        )
        label = method(VALIDATOR, "string Label")
        self.assertIn("value.GetString() is not { Length: > 0 and <= 512 } label", label)
        self.assertIn("string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl)", label)


if __name__ == "__main__":
    unittest.main()
