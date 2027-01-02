"""Read-only original WinUI and backend preflight. Only fixed status codes may leave this process.

For the isolated picker build use --backend DIR --special-manifest FILE
--manifest-sha256 HEX. Supply the independent payload-sha256.json build record
and its trusted digest, never a manifest or digest derived from the candidate.
"""
import hashlib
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
PICKER = 'Yomori.WebCapture.Windows.dll'
PICKER_DEPS = ('WinRT.Runtime', 'Microsoft.Windows.SDK.NET', 'SharpGen.Runtime', 'SharpGen.Runtime.COM',
               'Vortice.Mathematics', 'Vortice.DirectX', 'Vortice.DXGI', 'Vortice.Direct3D11')
PICKER_FILES = {PICKER: 'WebCaptureWindowsHash',
                **{f'webcapture/{dep}.dll': f'WebCaptureDependency.{dep}' for dep in PICKER_DEPS}}


class Failed(Exception):
    pass


def require(condition, code):
    if not condition:
        raise Failed(code)


def check_workspace_entry(run):
    # Check complete branches. An unrelated return in a worker must not hide fallthrough.
    parts = statements(run)
    routing = 'var desktop = StartupRouting.TryParseDesktop(args, out var activation);'
    require(parts.count(routing) == 1, 'desktop-routing')
    index = parts.index(routing) + 1
    require(parts[index:index+1] == [
        'if (!worker && !installMcp && !deploy && !diagnose && !agent && !host && !graphics && !desktop) '
        '{ Environment.ExitCode = 2; return; }'], 'desktop-arguments')
    require(len(parts) > index + 2 and parts[index+1].startswith('if (desktop || graphics) {') and
            run.count('Application.Start(') == run.count('new App(') == 1, 'desktop-entry')
    branch = parts[index+1]
    body = statements(branch.split('{', 1)[1][:-1])
    require(len(body) >= 5 and body[-5] == 'using var instance = new SingleInstance();' and
            body[-4] == 'if (!instance.TryClaim()) { stage = "app.activate"; '
                        'if (!instance.SignalExistingAsync(activation).GetAwaiter().GetResult()) '
                        'throw new InvalidOperationException(); return; }' and
            body[-3] == 'ApplyAppUserModelId();' and body[-2].startswith('Application.Start(') and
            body[-2].endswith('new App(instance, activation); });') and body[-1] == 'return;', 'desktop-instance')
    require('if (!RdpSessionService.IsElevated)' in branch and 'Environment.ExitCode = 3;' in branch and
            not re.search(r'\b(?:WorkspaceLaunchStore|MainViewModel|ConfigManager|CrashLog|AppPaths)\b',
                          ' '.join(parts[:index+2])), 'desktop-isolation')


REFRESH = ('Shell', 'Tasks', 'Channels', 'Settings', 'Graphics', 'History', 'Sky')
ADAPTATION_HOOKS = (
    ('RefreshPages', 'RefreshAdaptations', 'Adaptations.Refresh()'),
    ('DetachSession', 'DetachAdaptations', '_adaptations?.Dispose()'),
)


def check_refresh_parts(models, parts):
    # C# silently drops optional partial calls when an implementation is absent.
    calls = statements(method(models, 'RefreshPages'))
    require('_session.Changed += RefreshPages;' in method(models, 'HostPageModels') and
            '_session.Changed -= RefreshPages;' in method(models, 'DetachSession'), 'page-subscription')
    for area in REFRESH:
        signature = rf'^    partial void Refresh{area}\(\)'
        require(len(re.findall(signature + ';', models, re.M)) == 1 and
                calls.count(f'Refresh{area}();') == 1, 'page-refresh-' + area)
        bodies = [body for code in parts if 'partial class HostPageModels' in code
                  for body in re.findall(signature + r'\s*\{(.*?)^    \}', code, re.M | re.S)]
        require(len(bodies) == 1 and re.search(r'\b(?:Current|GraphicsSnapshot)\b', bodies[0]) and
                not re.match(r'\s*(?:return;|throw\b)', bodies[0]), 'page-implementation-' + area)

    # These two expression-bodied partials share a lazy projection. Detach must
    # dispose the existing instance without creating one during shutdown.
    for caller, name, target in ADAPTATION_HOOKS:
        signature = f'partial void {name}()'
        require(models.count(signature + ';') == 1 and
                statements(method(models, caller)).count(name + '();') == 1, 'page-call-' + name)
        implementations = [code for code in parts if 'partial class HostPageModels' in code and signature in code]
        require(len(implementations) == 1 and
                f'{signature} => {target};' in ' '.join(implementations[0].split()), 'page-implementation-' + name)


def check_original_app(app):
    source = read_csharp(app / 'App.xaml.cs', keep_literals=False)
    require(not re.search(r'\b(?:WorkspaceWindow|_workspaceWindow|MainViewModel|ConfigSaveCoordinator|'
                          r'RunSessionOwner|InitializeCalendarClockState|StartListeners)\b|new YomoriMcpServer\(', source),
            'desktop-ownership')
    ctor = method(source, 'App')
    require(re.search(r'Session = new HostSession\(Guid.Empty, queue\); '
                      r'PageModels = new HostPageModels\(Session\); '
                      r'Home = new HomePageModel\(PageModels, BooleanSettings\); .*InitializeComponent\(\);', ctor),
            'desktop-models')
    launch = source.split('protected override void OnLaunched(', 1)[1].split('{', 1)[1].split('\n    }', 1)[0]
    require(source.count('new MainWindow(') == 1 and statements(launch)[:2] == [
        'var window = new MainWindow();', 'MainWindow = window;'] and 'window.Activate();' in launch,
        'desktop-window')
    vm = app / 'ViewModels'
    project = ET.parse(app / 'Yomori.App.csproj')
    removed = {p for item in project.iter('Compile') if 'Remove' in item.attrib
               for pattern in item.get('Remove').replace('\\', '/').split(';') for p in app.glob(pattern)}
    models = vm / 'HostPageModels.cs'
    require(models not in removed, 'desktop-models')
    check_refresh_parts(read_csharp(models, keep_literals=False),
                        [read_csharp(path, keep_literals=False) for path in vm.glob('HostPageModels.*.cs')
                         if path not in removed])
    require(not any((app / 'Views').glob('WorkspaceWindow*')) and
            not any((app / 'Views' / f'{page}.Workspace.cs').exists()
                    for page in ('ChannelsPage', 'SettingsPage', 'TaskWorkspacePage')), 'retired-window')


def check_entries():
    app = SRC / 'Yomori.App'
    check_workspace_entry(method(read_csharp(app / 'Program.cs'), 'Run'))
    parser = method(read_csharp(app / 'StartupRouting.cs'), 'TryParseDesktop')
    require('if (args.Length == 0) return true;' in parser and 'args is ["--legacy-ui"]' in parser and
            'activation = new(Legacy: true);' in parser and 'args is not ["--host-workspace", var id, ..]' in parser and
            'args.Length is not (2 or 4)' in parser and 'workspace == Guid.Empty) return false;' in parser and
            'args[2] != "--show-run"' in parser and 'args[3].Length != 32' in parser and
            'Guid.TryParseExact(args[3], "N", out var batch)' in parser and 'batch == Guid.Empty) return false;' in parser and
            'activation = new(workspace, batch);' in parser and 'WorkspaceLaunchStore' not in parser, 'workspace-run')
    check_original_app(app)
    endpoint = read_csharp(app / 'ViewModels/HostSession.Windows.cs')
    launch = method(read_csharp(app / 'ViewModels/HostSession.Launch.cs'), 'LaunchInfo')
    require('Path.Combine(AppContext.BaseDirectory, "server")' in endpoint and
            'LaunchInfo(_server, _id, grants, mcp)' in endpoint and 'Process.Start(info)' in endpoint and
            'Path.Combine(server, "Yomori.Host.exe")' in launch and 'UseShellExecute = false' in launch and
            '"--workspace", id.ToString("N"), "--tray"' in launch, 'workspace-launch')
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


def check_projects(src, entries=ENTRIES.values()):
    pending = [src / name / f'{name}.csproj' for name in entries]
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
    return {path.stem for path in seen}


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


def unique_object(pairs):
    require(len({key.casefold() for key, _ in pairs}) == len(pairs), 'duplicate-key')
    return dict(pairs)


def special_manifest(root, path, digest):
    require(re.fullmatch(r'[0-9a-fA-F]{64}', digest) and
            not path.resolve(strict=True).is_relative_to(root.resolve(strict=True)), 'special-manifest')
    data = path.read_bytes()
    require(hashlib.sha256(data).hexdigest() == digest.lower(), 'manifest-digest')
    payload = json.loads(data, object_pairs_hook=unique_object)
    # The build record can also contain the desktop and Web payloads. Only these
    # exact server/client paths provide evidence for the two independent images.
    expected = {f'{role}/{name}.exe' for role, name in ENTRIES.items()} | {'server/' + p for p in PICKER_FILES}
    pins = {}
    for key, value in payload.items():
        require('\\' not in key and not {'', '.', '..'}.intersection(key.split('/')) and
                isinstance(value, str) and re.fullmatch(r'[0-9a-fA-F]{64}', value), 'special-manifest')
        if key.split('/')[0].casefold() in ENTRIES:
            pins[key] = value.lower()
    require(pins.keys() == expected, 'special-manifest')
    return pins


def check_special_index(name, deps, index, data, pins):
    # Some SharpGen/Vortice DLLs exist BOTH at the root (normal runtime assets)
    # and in webcapture/ (private load context). Never compare just basenames.
    active = deps['runtimeTarget']['name']
    target = deps['targets'][active]
    require(target.keys() == deps['libraries'].keys() and
            all(key == active or not value for key, value in deps['targets'].items()), 'special-target')
    require(len({p.casefold() for p in index}) == len(index), 'duplicate-bundle-item')
    expected = {name + '.deps.json': 3, name + '.runtimeconfig.json': 4}
    for library, item in target.items():
        lib = library.split('/')[0]
        require(lib.casefold() != PICKER[:-4].casefold() and
                all(dep.casefold() != PICKER[:-4].casefold() for dep in item.get('dependencies', {})), 'picker-in-deps')
        for asset in item.get('runtime', {}):
            leaf = asset.replace('\\', '/').split('/')[-1]
            require(leaf not in expected and leaf.casefold() != PICKER.casefold(), 'special-asset')
            if leaf.casefold().startswith('yomori.'):
                require(lib.startswith('Yomori.') and leaf == lib + '.dll', 'special-asset')
            expected[leaf] = 1
    if name == ENTRIES['server']:
        expected.update(dict.fromkeys(PICKER_FILES, 1))
    else:
        require(not any(dep + '.dll' in expected for dep in PICKER_DEPS), 'picker-role')
    require({path: entry[2] for path, entry in index.items()} == expected, 'special-bundle')
    if name == ENTRIES['server']:
        for path in PICKER_FILES:
            start, size, _ = index[path]
            require(1024 <= size <= 64 * 1024 * 1024 and
                    hashlib.sha256(data[start:start + size]).hexdigest() == pins['server/' + path], 'picker-digest')


def read_bundle(exe, name, *, special=None):
    with exe.open('rb') as stream, mmap.mmap(stream.fileno(), 0, access=mmap.ACCESS_READ) as data:
        if special is not None:
            role = 'server' if name == ENTRIES['server'] else 'client'
            require(hashlib.sha256(data).hexdigest() == special[f'{role}/{name}.exe'], role + '-digest')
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
        entries, index = {}, {}
        for _ in range(count):
            start, size, compressed, kind = struct.unpack('<qqqB', data.read(25))
            path = string().replace('\\', '/')
            filename = path.split('/')[-1]
            require(not FRONTEND.fullmatch(filename), 'frontend-in-bundle')
            require(compressed == 0 and 0 < start < start + size <= header, 'bundle-range')
            if special is not None:
                require(path not in index, 'duplicate-bundle-item')
                index[path] = (start, size, kind)
            if filename.startswith('Yomori.'):
                require(filename not in entries, 'duplicate-bundle-item')
                entries[filename] = (start, size, kind)
        require(entries.get(name + '.deps.json') == (dep, ds, 3) and
                entries.get(name + '.runtimeconfig.json') == (config, cs, 4), 'bundle-manifest')
        deps = json.loads(data[dep:dep + ds], object_pairs_hook=unique_object if special is not None else None)
        if special is not None:
            check_special_index(name, deps, index, data, special)
            entries.update({p: index[p] for p in PICKER_FILES if p in index})
        return deps, {file: data[start:start + size]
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
        $pins = @{}
        foreach ($id in $def.GetCustomAttributes()) {
            $attribute = $md.GetCustomAttribute($id)
            if ($attribute.Constructor.Kind -ne 'MemberReference') { continue }
            $member = $md.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
            if ($member.Parent.Kind -ne 'TypeReference') { continue }
            $type = $md.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$member.Parent)
            if ($checkPicker -and $md.GetString($type.Name) -ceq 'AssemblyMetadataAttribute' -and
                $md.GetString($type.Namespace) -ceq 'System.Reflection') {
                $blob = $md.GetBlobReader($attribute.Value)
                if ($blob.ReadUInt16() -ne 1) { throw 'invalid metadata' }
                $key = $blob.ReadSerializedString()
                if ($key -imatch '^WebCapture(WindowsHash|Dependency)') {
                    if ($pins.ContainsKey($key)) { throw 'duplicate pin' }
                    $pins[$key] = $blob.ReadSerializedString()
                }
            }
            if ($md.GetString($type.Name) -ceq 'AssemblyInformationalVersionAttribute' -and
                $md.GetString($type.Namespace) -ceq 'System.Reflection') {
                $blob = $md.GetBlobReader($attribute.Value)
                if ($blob.ReadUInt16() -eq 1) { $build = $blob.ReadSerializedString() }
            }
        }
        @{Name=$md.GetString($def.Name); Build=$build; References=$refs; Pins=$pins} | ConvertTo-Json -Compress
    } finally { $pe.Dispose() }
}
"""


def check_assemblies(assemblies, *, special=None, package_version=None):
    payload = b''.join(struct.pack('<i', len(blob)) + blob for blob in assemblies.values()) + bytes(4)
    script = ('$checkPicker=$true\n' if special is not None else '$checkPicker=$false\n') + METADATA
    result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', script],
                            input=payload, capture_output=True, timeout=15, cwd=ROOT)
    rows = result.stdout.splitlines()
    require(not result.returncode and len(rows) == len(assemblies), 'assembly-metadata')
    versions = set()
    for filename, row in zip(assemblies, rows):
        info = json.loads(row)
        private = special is not None and filename in PICKER_FILES and filename != PICKER
        require(info['Name'] + '.dll' == (Path(filename).name if private else filename), 'assembly-identity')
        require(info['Build'], 'missing-build')
        if not private:  # Third-party versions are bound by individual hashes, not the suite version.
            versions.add(info['Build'])
        require(not any(FRONTEND.fullmatch(ref) for ref in info['References']), 'frontend-assembly')
        if special is not None:
            expected = {}
            if filename == 'Yomori.Host.dll':
                expected = {key: special['server/' + path] for path, key in PICKER_FILES.items()}
            require({key: value.lower() for key, value in info['Pins'].items()} == expected, 'picker-metadata')
            suite_refs = {ref for ref in info['References'] if ref.casefold().startswith('yomori.')}
            if filename == PICKER:
                require(suite_refs == {'Yomori.WebCapture'}, 'picker-contract')
            elif private:
                require(not suite_refs, 'picker-reference')
            else:
                require(all(ref.casefold() != PICKER[:-4].casefold() for ref in suite_refs), 'picker-reference')
    require(len(versions) == 1, 'mixed-assembly-versions')
    if special is not None:
        require(versions.pop().split('+')[0] == package_version, 'assembly-package-version')


def check_backend(root, *, special=None):
    # Reject mixed layouts and inspect only the two roles and their manifests.
    require(all((root / folder).is_dir() for folder in ENTRIES), 'backend-layout')
    if special is not None:
        require({p.name for p in root.iterdir()} == ENTRIES.keys(), 'special-layout')
        for role, name in ENTRIES.items():
            directory = root / role
            exe = directory / (name + '.exe')
            require(directory.resolve() == root.resolve() / role and
                    [p.name for p in directory.iterdir()] == [exe.name] and
                    exe.resolve(strict=True) == directory.resolve() / exe.name, 'special-layout')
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
            require(special is None, 'special-layout')
            layouts.add('directory')
            require((directory / (name + '.runtimeconfig.json')).is_file(), folder + '-files')
            deps = json.loads(manifest.read_text('utf-8-sig'))
            files = {p.name: p.read_bytes() for p in directory.glob('Yomori.*.dll')}
        else:
            layouts.add('single-file')
            require(all(p == exe or p.suffix.lower() == '.pdb' for p in directory.iterdir()), 'bundle-layout')
            deps, files = read_bundle(exe, name, special=special)
        libraries = {key.split('/')[0] for key in deps['libraries']}
        versions.update(key.split('/')[1] for key in deps['libraries'] if key.startswith('Yomori.'))
        expected = {lib + '.dll' for lib in libraries if lib.startswith('Yomori.')}
        if special is not None:
            # Reject a role that "legitimizes" an extra Yomori DLL by declaring it in its own deps.
            require(expected == {project + '.dll' for project in check_projects(SRC, [name])}, 'special-projects')
            if folder == 'server':
                expected.update(PICKER_FILES)
        require({name, 'Yomori.Contracts', 'Yomori.Transport'} <= libraries and expected == files.keys(),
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
    check_assemblies(assemblies, special=special, package_version=versions.pop())
    return layouts.pop()


def preflight(args):
    strict = '--require-acceptance' in args
    if strict:
        args = [arg for arg in args if arg != '--require-acceptance']
    try:
        require(not args or (len(args) in (2, 6) and args[0] == '--backend' and args[1]), 'arguments')
        special = None
        if len(args) == 6:
            require(args[2] == '--special-manifest' and args[3] and args[4] == '--manifest-sha256', 'arguments')
            special = special_manifest(Path(args[1]), Path(args[3]), args[5])
        check_entries()
        check_projects(SRC)
        check_versions()
        pending = acceptance((ROOT / 'docs/yomori-frontend-backend-separation-plan.md').read_text('utf-8'))
        layout = check_backend(Path(args[1]), special=special) if args else None
    except Failed as error:
        return 1, f'FAIL {error}'
    except Exception:
        # Parser diagnostics and filesystem exceptions can contain paths and file contents.
        return 1, 'FAIL unreadable-or-invalid-input'
    status = 'BLOCKED' if pending else 'MANUAL-REVIEW'
    evidence = 'source' + (f' backend={layout}' if layout else '')
    if special is not None:
        evidence += ' picker=verified'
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
                ('TryParseDesktop(args, out var activation)', 'IsLegacyAgent(args)'),
                (' && !desktop)', ')'),
                ('Environment.ExitCode = 2; return;', 'Environment.ExitCode = 2;'),
                ('if (desktop || graphics)', 'if (graphics)'),
                ('!instance.TryClaim()', 'instance.TryClaim()'),
                ('SignalExistingAsync(activation)', 'SignalExistingAsync(default)'),
                ('throw new InvalidOperationException(); return;', 'throw new InvalidOperationException();'),
                ('new App(instance, activation);', 'new App(instance, default);'),
                ('activation); }); return;', 'activation); });')):
            with self.subTest(original=original):
                self.assertIn(original, run)
                with self.assertRaisesRegex(Failed, 'desktop-'):
                    check_workspace_entry(run.replace(original, broken, 1))

    def test_optional_partials_require_live_bodies_and_calls(self):
        vm = SRC / 'Yomori.App/ViewModels'
        models = read_csharp(vm / 'HostPageModels.cs', keep_literals=False)
        parts = [read_csharp(path, keep_literals=False) for path in vm.glob('HostPageModels.*.cs')]
        check_refresh_parts(models, parts)
        for area in REFRESH:
            with self.subTest(area=area):
                signature = f'partial void Refresh{area}()'
                remaining = [part for part in parts if signature not in part]
                stub = 'partial class HostPageModels\n{\n    ' + signature + '\n    {\n        return;\n    }\n}'
                for broken in (remaining, remaining + [stub]):
                    with self.assertRaisesRegex(Failed, 'page-implementation-' + area):
                        check_refresh_parts(models, broken)
                with self.assertRaisesRegex(Failed, 'page-refresh-' + area):
                    check_refresh_parts(models.replace(f'        Refresh{area}();', ''), parts)

    def test_adaptation_projection_requires_both_refresh_and_detach(self):
        vm = SRC / 'Yomori.App/ViewModels'
        models = read_csharp(vm / 'HostPageModels.cs', keep_literals=False)
        parts = [read_csharp(path, keep_literals=False) for path in vm.glob('HostPageModels.*.cs')]
        check_refresh_parts(models, parts)
        for _, name, target in ADAPTATION_HOOKS:
            signature = f'partial void {name}()'
            original = f'{signature} => {target};'
            for replacement in ('', signature + ' { }', signature + ' => Adaptations.Dispose();'):
                with self.subTest(name=name, replacement=replacement):
                    broken = [part.replace(original, replacement) for part in parts]
                    with self.assertRaisesRegex(Failed, 'page-implementation-' + name):
                        check_refresh_parts(models, broken)
            with self.subTest(name=name), self.assertRaisesRegex(Failed, 'page-call-' + name):
                check_refresh_parts(models.replace(f'        {name}();', ''), parts)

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
