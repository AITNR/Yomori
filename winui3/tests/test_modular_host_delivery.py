"""Read-only workspace preflight. Only fixed status codes may leave this process."""
import json
import mmap
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
import tomllib
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from _csharp_checks import method, read_csharp, statements

ROOT = Path(__file__).resolve().parents[2]
WINUI = ROOT / 'winui3'
SRC = WINUI / 'src'
ENTRIES = {'server': 'Yomori.Host', 'client': 'Yomori.Control'}


class Failed(Exception):
    pass


def require(condition, code):
    if not condition:
        raise Failed(code)


def check_workspace_entry(run):
    # Check whole branches: a return in the other arm must not mask a fallthrough.
    first, *later = statements(run)
    require(first.startswith('if (args.Length == 0 || args is ["--host-workspace", ..]) {') and
            first.endswith('}') and 'FailureLog.Configure(AppPaths.LogDir);' in later, 'workspace-entry')
    body = statements(first.split('{', 1)[1][:-1])
    require(body[:3] == ['stage = "app.workspace-launch";', 'Guid workspace;', 'string? run = null;'] and
            body[3:5] == [
                'if (args.Length == 0) { if (!StartupRouting.TryResolveDefault(WorkspaceLaunchStore.GetOrCreate, '
                'WorkspaceLaunchStore.List, AskWorkspaceRecovery, out workspace)) { Environment.ExitCode = 1; return; } }',
                'else if (!StartupRouting.TryParseWorkspace(args, out workspace, out run)) '
                '{ Environment.ExitCode = 2; return; }'], 'workspace-argument')
    require(len(body) == 10 and body[5:8] == ['HostWorkspace = workspace;', 'WorkspaceRun = run;',
                                             'stage = "app.workspace-xaml";'] and
            body[8].startswith('Application.Start(') and 'new App();' in body[8] and
            body[9] == 'return;', 'workspace-xaml')


def check_entries():
    app = SRC / 'Yomori.App'
    check_workspace_entry(method(read_csharp(app / 'Program.cs'), 'Run'))
    parser = method(read_csharp(app / 'StartupRouting.cs'), 'TryParseWorkspace')
    require('args.Length is not (2 or 4)' in parser and 'workspace == Guid.Empty' in parser and
            'args[2] != "--show-run"' in parser and 'args[3].Length != 32' in parser and
            'Guid.TryParseExact(args[3], "N", out var id)' in parser and 'id == Guid.Empty' in parser and
            'run = id.ToString("N");' in parser and 'WorkspaceLaunchStore' not in parser, 'workspace-run')
    launch = read_csharp(app / 'App.xaml.cs').split('void OnLaunched(', 1)[1].split('\n    }', 1)[0]
    branches = statements(launch.split('{', 1)[1])
    require(branches[0].startswith('if (Program.HostWorkspace is Guid workspace) {') and
            'new WorkspaceWindow(workspace)' in branches[0] and branches[0].endswith('return; }') and
            any(s.startswith('MainWindow = new MainWindow(') for s in branches[1:]), 'default-entry')
    window = read_csharp(app / 'Views/WorkspaceWindow.cs')
    require('Path.Combine(AppContext.BaseDirectory, "server")' in window and
            'Path.Combine(_server, "Yomori.Host.exe")' in window and
            '"--workspace", _id.ToString("N")' in window, 'workspace-launch')
    host = read_csharp(SRC / 'Yomori.Host/Program.cs')
    control = read_csharp(SRC / 'Yomori.Control/Program.cs')
    require('args[0] != "--workspace"' in host and 'workspaceId == Guid.Empty' in host and
            'new Workspace(workspaceId)' in host and '"client", "Yomori.Control.exe"' in host,
            'server-entry')
    require('workspace == Guid.Empty' in control and
            'new HostClient(workspace, Path.Combine(AppContext.BaseDirectory, "..", "server"))' in control and
            'client.SendAsync(' in control, 'control-entry')


# Check runtime identities, not the folder holding the source of shared .NET types.
FRONTEND = re.compile(r'^(?:Yomori(?:\.App)?(?:\.(?:exe|dll|deps\.json|runtimeconfig\.json))?|'
                      r'Microsoft\.(?:UI|WinUI|WindowsAppSDK|WindowsAppRuntime)(?:\..*)?)$', re.I)


def check_projects(src):
    pending = [src / name / f'{name}.csproj' for name in ENTRIES.values()]
    seen = set()
    while pending:
        path = pending.pop()
        if path in seen:
            continue
        seen.add(path)
        require(path.is_relative_to(src) and path.stem.lower() != 'yomori.app', 'frontend-project')
        project = ET.parse(path)
        if path.stem in ENTRIES.values():
            require(project.findtext('.//OutputType') == 'Exe' and
                    project.findtext('.//AssemblyName', path.stem) == path.stem, 'executable')
        for item in project.iter():
            include = item.get('Include', '').replace('\\', '/')
            if item.tag == 'ProjectReference':
                pending.append((path.parent / include).resolve(strict=True))
            if item.tag in ('UseWinUI', 'UseWPF'):
                require((item.text or '').strip().lower() == 'false', 'ui-framework')
            require(item.tag not in ('Page', 'ApplicationDefinition', 'Import'), 'ui-project-item')
            if item.tag == 'HintPath':
                include = (item.text or '').strip().replace('\\', '/')
            elif item.tag not in ('Reference', 'PackageReference', 'FrameworkReference', 'Compile', 'Content', 'None'):
                continue  # InternalsVisibleTo grants access without loading that assembly.
            name = include.rsplit('/', 1)[-1].split(',')[0].strip()
            require(not FRONTEND.fullmatch(name) and not name.lower().endswith(('.xaml', '.xaml.cs')) and
                    'yomori.app/views/' not in include.lower(), 'frontend-reference')


def check_versions():
    contract = read_csharp(SRC / 'Yomori.Contracts/Protocol.cs', keep_literals=False)
    pairs = re.findall(r'const\s+int\s+Major\s*=\s*(\d+)\s*,\s*Minor\s*=\s*(\d+)\s*,', contract)
    require(len(pairs) == 1, 'contract-version')
    agent = WINUI / 'agent-rs'
    version = tomllib.loads((agent / 'Cargo.toml').read_text('utf-8'))['package']['version']
    packages = tomllib.loads((agent / 'Cargo.lock').read_text('utf-8'))['package']
    require([p['version'] for p in packages if p['name'] == 'yomori-agent'] == [version], 'agent-lock')
    for path, code in ((ROOT / 'docs/yomori-host-workspace-guide.md', 'guide'),
                       (WINUI / 'docs/agent-protocol.md', 'protocol')):
        doc = path.read_text('utf-8')
        versions = re.findall(r'^Host 管道协议 `([^`]+)`，配套 Rust 代理 `([^`]+)`。', doc, re.M)
        require(versions == [('.'.join(pairs[0]), version)], code + '-version')
        require(all(name in doc for name in ('--host-workspace', '--show-run', '--legacy-ui', 'server', 'client',
                                              'Yomori.Host.exe', 'Yomori.Control.exe')), code + '-entry')


def acceptance(plan):
    matrix = plan.split('## 12. ', 1)[1].split('### 12.1 ', 1)[0]
    require(re.findall(r'^\| (A\d\d) \|', matrix, re.M) == [f'A{i:02}' for i in range(1, 19)],
            'acceptance-matrix')
    final = plan.split('## 15. ', 1)[1].split('\n### ', 1)[0]
    rows = re.findall(r'^- \[([ xX])\] (.+)$', final, re.M)
    topics = ('独立启动', '唯一负责方', '重新接入', 'A01–A18', '长时稳定', '升级和回退')
    require(len(rows) == len(topics) and all(topic in row for topic, (_, row) in zip(topics, rows)),
            'acceptance-checklist')
    return sum(mark == ' ' for mark, _ in rows)


# .NET 8 uses uncompressed v6 bundles in build.yml. Read the apphost marker,
# not a substring search for assembly names in arbitrary executable data.
BUNDLE = bytes.fromhex('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae')


def read_bundle(exe, name):
    with exe.open('rb') as stream, mmap.mmap(stream.fileno(), 0, access=mmap.ACCESS_READ) as data:
        marker = data.find(BUNDLE)
        require(marker >= 8, 'bundle-marker')
        header, = struct.unpack_from('<q', data, marker - 8)
        require(marker < header < len(data), 'bundle-header')
        data.seek(header)
        major, minor, count = struct.unpack('<iii', data.read(12))
        require((major, minor) == (6, 0) and 0 < count <= 4096, 'bundle-format')

        def string():
            length = data.read_byte()
            if length >= 128:
                length = length - 128 + 128 * data.read_byte()
            require(0 < length < 16384 and data.tell() + length <= len(data), 'bundle-string')
            return data.read(length).decode('utf-8')

        string()  # bundle ID
        dep, ds, config, cs, _ = struct.unpack('<qqqqQ', data.read(40))
        entries = {}
        for _ in range(count):
            start, size, compressed, kind = struct.unpack('<qqqB', data.read(25))
            filename = string().replace('\\', '/').split('/')[-1]
            require(not FRONTEND.fullmatch(filename), 'frontend-in-bundle')
            require(compressed == 0 and 0 < start < start + size <= header, 'bundle-range')
            if filename.startswith('Yomori.'):
                require(filename not in entries, 'duplicate-bundle-item')
                entries[filename] = (start, size, kind)
        require(entries.get(name + '.deps.json') == (dep, ds, 3) and
                entries.get(name + '.runtimeconfig.json') == (config, cs, 4), 'bundle-manifest')
        return json.loads(data[dep:dep + ds]), {file: data[start:start + size]
            for file, (start, size, kind) in entries.items() if kind == 1}


# PEReader inspects metadata without loading or executing the application. Only
# length-prefixed assembly bytes cross stdin. Never forward parser diagnostics.
METADATA = r"""
$ErrorActionPreference = 'Stop'
$reader = [IO.BinaryReader]::new([Console]::OpenStandardInput())
while (($size = $reader.ReadInt32()) -gt 0) {
    $stream = [IO.MemoryStream]::new($reader.ReadBytes($size), $false)
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $def = $md.GetAssemblyDefinition()
        $refs = @(foreach ($id in $md.AssemblyReferences) { $md.GetString($md.GetAssemblyReference($id).Name) })
        $build = $null
        foreach ($id in $def.GetCustomAttributes()) {
            $attribute = $md.GetCustomAttribute($id)
            if ($attribute.Constructor.Kind -ne 'MemberReference') { continue }
            $member = $md.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
            if ($member.Parent.Kind -ne 'TypeReference') { continue }
            $type = $md.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$member.Parent)
            if ($md.GetString($type.Name) -ceq 'AssemblyInformationalVersionAttribute' -and
                $md.GetString($type.Namespace) -ceq 'System.Reflection') {
                $blob = $md.GetBlobReader($attribute.Value)
                if ($blob.ReadUInt16() -eq 1) { $build = $blob.ReadSerializedString() }
            }
        }
        @{Name=$md.GetString($def.Name); Build=$build; References=$refs} | ConvertTo-Json -Compress
    } finally { $pe.Dispose() }
}
"""


def check_assemblies(assemblies):
    payload = b''.join(struct.pack('<i', len(blob)) + blob for blob in assemblies.values()) + bytes(4)
    result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', METADATA],
                            input=payload, capture_output=True, timeout=15, cwd=ROOT)
    rows = result.stdout.splitlines()
    require(not result.returncode and len(rows) == len(assemblies), 'assembly-metadata')
    versions = set()
    for filename, row in zip(assemblies, rows):
        info = json.loads(row)
        require(info['Name'] + '.dll' == filename, 'assembly-identity')
        require(info['Build'], 'missing-build')
        versions.add(info['Build'])
        require(not any(FRONTEND.fullmatch(ref) for ref in info['References']), 'frontend-assembly')
    require(len(versions) == 1, 'mixed-assembly-versions')


def check_backend(root):
    # Reject mixed layouts and inspect only the two roles and their manifests.
    require(all((root / folder).is_dir() for folder in ENTRIES), 'backend-layout')
    for path in root.rglob('*'):
        require(not FRONTEND.fullmatch(path.name), 'frontend-file')
    assemblies, layouts, versions = {}, set(), set()
    for folder, name in ENTRIES.items():
        directory = root / folder
        exe = directory / (name + '.exe')
        require(exe.is_file() and exe.stat().st_size >= 1024, folder + '-files')
        with exe.open('rb') as stream:
            require(stream.read(2) == b'MZ', 'entry-image')
            stream.seek(60)
            stream.seek(struct.unpack('<I', stream.read(4))[0])
            require(stream.read(4) == b'PE\0\0', 'entry-image')
        manifest = directory / (name + '.deps.json')
        if manifest.is_file():
            layouts.add('directory')
            require((directory / (name + '.runtimeconfig.json')).is_file(), folder + '-files')
            deps = json.loads(manifest.read_text('utf-8-sig'))
            files = {p.name: p.read_bytes() for p in directory.glob('Yomori.*.dll')}
        else:
            layouts.add('single-file')
            require(all(p == exe or p.suffix.lower() == '.pdb' for p in directory.iterdir()), 'bundle-layout')
            deps, files = read_bundle(exe, name)
        libraries = {key.split('/')[0] for key in deps['libraries']}
        versions.update(key.split('/')[1] for key in deps['libraries'] if key.startswith('Yomori.'))
        require({name, 'Yomori.Contracts', 'Yomori.Transport'} <= libraries and
                {lib + '.dll' for lib in libraries if lib.startswith('Yomori.')} == files.keys(),
                folder + '-dependencies')
        require(not any(FRONTEND.fullmatch(lib) for lib in libraries), 'frontend-dependency')
        for target in deps['targets'].values():
            for library in target.values():
                for kind in ('runtime', 'native', 'runtimeTargets'):
                    require(not any(FRONTEND.fullmatch(Path(asset).name) for asset in library.get(kind, {})),
                            'frontend-asset')
        for file, content in files.items():
            require(file not in assemblies or assemblies[file] == content, 'mixed-build')
            assemblies[file] = content
    require(len(layouts) == len(versions) == 1, 'mixed-package')
    check_assemblies(assemblies)
    return layouts.pop()


def preflight(args):
    strict = '--require-acceptance' in args
    if strict:
        args = [arg for arg in args if arg != '--require-acceptance']
    try:
        require(not args or (len(args) == 2 and args[0] == '--backend' and args[1]), 'arguments')
        check_entries()
        check_projects(SRC)
        check_versions()
        pending = acceptance((ROOT / 'docs/yomori-frontend-backend-separation-plan.md').read_text('utf-8'))
        layout = check_backend(Path(args[1])) if args else None
    except Failed as error:
        return 1, f'FAIL {error}'
    except Exception:
        # Parser diagnostics and filesystem exceptions can contain paths and file contents.
        return 1, 'FAIL unreadable-or-invalid-input'
    status = 'BLOCKED' if pending else 'MANUAL-REVIEW'
    evidence = 'source' + (f' backend={layout}' if layout else '')
    if strict and pending:
        return 2, f'BLOCKED S9 pending={pending} | checked {evidence}'
    return 0, f'PASS {evidence} | S9 {status} pending={pending}'


class HostDeliveryTests(unittest.TestCase):
    def test_current_sources(self):
        code, report = preflight([])
        self.assertEqual(code, 0, report)

    def test_default_and_explicit_entry_reject_wrong_binding_or_fallthrough(self):
        run = method(read_csharp(SRC / 'Yomori.App/Program.cs'), 'Run')
        for original, broken in (
                ('args.Length == 0 || ', ''),
                ('stage = "app.workspace-launch";', ''),
                ('WorkspaceLaunchStore.GetOrCreate,', 'WorkspaceLaunchStore.GetOrCreate(),'),
                ('WorkspaceLaunchStore.List,', 'Other.List,'),
                ('Environment.ExitCode = 1; return;', 'Environment.ExitCode = 1;'),
                ('Environment.ExitCode = 2; return;', 'Environment.ExitCode = 2;'),
                ('HostWorkspace = workspace;', 'WorkspaceLaunchStore.SetDefault(workspace); HostWorkspace = workspace;'),
                ('WorkspaceRun = run;', 'WorkspaceRun = null;'),
                ('new App(); }); return;', 'new App(); });')):
            with self.subTest(original=original):
                self.assertIn(original, run)
                with self.assertRaisesRegex(Failed, 'workspace-'):
                    check_workspace_entry(run.replace(original, broken, 1))

    def test_contract_drift_requires_updated_documentation(self):
        with patch(__name__ + '.read_csharp', return_value='const int Major = 0, Minor = 0, MaxBytes = 1;'):
            with self.assertRaisesRegex(Failed, 'guide-version'):
                check_versions()

    def test_missing_and_malformed_entries_do_not_print_private_paths(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)
            for folder in ENTRIES:
                (root / folder).mkdir()
            exe = root / 'server/Yomori.Host.exe'
            for fake, code in [(b'', 'server-files'), (bytes(2048), 'entry-image')]:
                exe.write_bytes(fake)
                self.assertEqual(preflight(['--backend', scratch]), (1, 'FAIL ' + code))
            (root / 'client/MICROSOFT.UI.XAML.DLL').touch()
            self.assertEqual(preflight(['--backend', scratch]), (1, 'FAIL frontend-file'))

    def test_single_file_manifest_without_managed_code_is_insufficient(self):
        # Exercise the v6 reader separately from the mandatory CLR metadata check.
        with tempfile.TemporaryDirectory() as scratch:
            exe = Path(scratch) / 'Yomori.Host.exe'
            prefix = bytes(64) + struct.pack('<q', 128) + BUNDLE
            data = prefix.ljust(110, b'\0') + b'{}{}fake'
            header = struct.pack('<iii', 6, 0, 3) + b'\x01x' + struct.pack('<qqqqQ', 110, 2, 112, 2, 0)

            def item(offset, size, kind, path):
                return struct.pack('<qqqBB', offset, size, 0, kind, len(path)) + path

            body = (data.ljust(128, b'\0') + header + item(110, 2, 3, b'Yomori.Host.deps.json') +
                    item(112, 2, 4, b'Yomori.Host.runtimeconfig.json'))
            exe.write_bytes(body + item(114, 4, 1, b'Yomori.Host.dll'))
            _, files = read_bundle(exe, 'Yomori.Host')
            self.assertEqual(files, {'Yomori.Host.dll': b'fake'})
            with self.assertRaisesRegex(Failed, 'assembly-metadata'):
                check_assemblies(files)
            exe.write_bytes(body + item(114, 4, 1, b'Microsoft.UI.Xaml.dll'))
            with self.assertRaisesRegex(Failed, 'frontend-in-bundle'):
                read_bundle(exe, 'Yomori.Host')

    def test_missing_evidence_is_not_approval(self):
        plan = (ROOT / 'docs/yomori-frontend-backend-separation-plan.md').read_text('utf-8')
        with self.assertRaisesRegex(Failed, 'acceptance-matrix'):
            acceptance(plan.replace('| A17 |', '| A00 |'))
        with self.assertRaisesRegex(Failed, 'acceptance-checklist'):
            acceptance(plan.replace('唯一负责方', ''))
        self.assertEqual(preflight(['--require-acceptance'])[0], 2 if acceptance(plan) else 0)

    def test_transitive_ui_dependency(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            for name in ENTRIES.values():
                folder = root / name
                folder.mkdir()
                (folder / f'{name}.csproj').write_text(
                    '<Project><OutputType>Exe</OutputType><ProjectReference Include="../shared.csproj"/></Project>')
            (root / 'shared.csproj').write_text('<Project><PackageReference Include="Microsoft.WindowsAppSDK"/></Project>')
            with self.assertRaisesRegex(Failed, 'frontend-reference'):
                check_projects(root)


if __name__ == '__main__':
    exit_code, summary = preflight(sys.argv[1:])
    print(summary)
    sys.exit(exit_code)
