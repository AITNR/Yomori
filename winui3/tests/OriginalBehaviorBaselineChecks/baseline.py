"""Read-only P0 check. Normal runs need only the checked-out tree and the standard library."""
import argparse
from collections import defaultdict
from functools import lru_cache
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
SRC = ROOT / 'winui3/src'
REVISION = '71c13dd4496fdf55abe6c57006b74721edaeffd3'
INDEX_SHA256 = '92a4545df58cf0e05033cb78853eac7b74ad0efcc9e722f550207656f91650c9'
MANIFEST = HERE / 'BASELINE.md'
INDEX = HERE / 'baseline.json'
WINDOW = 'Yomori.App/Views/MainWindow.xaml'
HOST = 'Yomori.Host/HostState'
SESSION = 'Yomori.App/ViewModels/HostSession.Commands.cs'
REF = re.compile(r'(Yomori\.[A-Za-z.]+/(?:\w+/)*[\w.]+\.cs)#(\w+(?:,\w+)*)')


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def current(path):
    return (SRC / path).read_text(encoding='utf-8-sig')


def history(path):
    # Explicit audit only. Avoid fetching a missing object from a partial clone.
    return subprocess.check_output(
        ['git', '-c', 'core.commitGraph=false', 'show', REVISION + ':winui3/src/' + path],
        cwd=ROOT, env=dict(os.environ, GIT_NO_LAZY_FETCH='1', GIT_OPTIONAL_LOCKS='0'))


def tables(doc):
    require(REVISION in doc, 'wrong baseline revision')
    rows, owners = {}, {}
    for line in doc.splitlines():
        if not line.startswith('| '):
            continue
        parts = [p.strip() for p in line.strip('|').split('|')]
        key = parts[0]
        if key in {'编号', '资源', '---'}:
            continue
        if re.fullmatch('[A-Z][0-9]{2}', key):
            target, count = rows, 9
        else:
            require(re.fullmatch('[a-z]+', key), 'bad resource key ' + key)
            target, count = owners, 5
        require(key not in target, 'duplicate row ' + key)
        require(len(parts) == count and all(parts) and line.endswith('|'), 'bad columns ' + key)
        target[key] = parts[1:]
    return rows, owners


def references(value):
    for item in value.split():
        match = REF.fullmatch(item)
        require(match and '..' not in item, 'bad source reference ' + item)
        path, symbols = match.groups()
        for symbol in symbols.split(','):
            yield path, symbol


def without_comments(source):
    # Preserve line offsets and quoted command names. This is a lexical guard, not a C# compiler.
    tokens = r'@"(?:[^"]|"")*"|"(?:[^"\\\n]|\\.)*"|//[^\n]*|/\*.*?\*/'
    return re.sub(tokens, lambda m: '\n' * m[0].count('\n') if m[0].startswith('/') else m[0],
                  source, flags=re.S)


# Methods, constructors, and explicit interface implementations (including tuple results).
DECL = re.compile(
    r'^[ \t]*(?:(?:public|private|protected|internal)\s+(?:[\w.,<>?\[\] ()]+\s+)?'
    r'|partial void\s+|async Task(?:<\w+>)?\s+'
    r'|[\w.,<>?\[\] ()]+\s+I\w+\.)(\w+)\s*\(', re.M)


def declarations(source):
    code = without_comments(source)
    result = {}
    for match in DECL.finditer(code):
        result.setdefault(match[1], 1 + code.count('\n', 0, match.start(1)))
    return result


def navigation(xaml, code):
    tags = [node.get('Tag') for node in ET.fromstring(xaml).iter()
            if node.get('Tag') and not node.get('Tag').startswith('{')]
    code = without_comments(code)
    constants = dict(re.findall(r'const string (\w+Tag) = "([^"]+)"', code))
    routes, pending = {}, []
    for case, page in re.findall(r'case ("[a-z-]+"|\w+Tag):|ContentFrame\.Navigate\(typeof\(Views\.(\w+)\)', code):
        if case:
            pending.append(constants.get(case, case.strip('"')))
        else:
            for key in pending:
                routes[key] = page
            pending.clear()
    targets = re.findall(r'ContentFrame\.Navigate\(typeof\(Views\.(\w+)\)', code)
    require('RdpChannelPage' in targets and 'HomePage' in targets, 'missing dynamic channel or home')
    return dict(tags=tags, routes=routes, targets=sorted(set(targets)))


def old_refs(rows):
    wanted = defaultdict(set)
    for _, original, trial, *_ in rows.values():
        for entry in (original, trial):
            if entry != '—':
                for path, method in references(entry):
                    wanted[path].add(method)
    return wanted


def historical_index(rows, reader=history):
    wanted = old_refs(rows)
    wanted[WINDOW] = set()
    wanted[HOST + '.cs'] = {'DispatchAsync', 'Write', 'Project'}
    wanted[HOST + '.MirrorCredential.cs'] = {'IsMirrorRequest'}
    files, sources = {}, {}
    for path in sorted(wanted):
        raw = reader(path)
        text = raw.decode('utf-8-sig')
        sources[path] = text
        decl = declarations(text)
        missing = wanted[path] - decl.keys()
        require(not missing, 'missing old declaration ' + path + ' ' + str(sorted(missing)))
        files[path] = dict(sha256=hashlib.sha256(raw).hexdigest(),
                           lines={symbol: decl[symbol] for symbol in sorted(wanted[path])})
    trial_files = {path for row in rows.values() if row[2] != '—' for path, _ in references(row[2])}
    commands = command_set(lambda path: without_comments(sources[path]), historical=True)
    for path in sorted(trial_files):
        labels = set(re.findall(r'"([\w.-]+)"', without_comments(sources[path])))
        files[path]['trialLiterals'] = sorted(commands & labels)
    return dict(revision=REVISION, files=files, commands=sorted(commands),
                navigation=navigation(sources[WINDOW], sources[WINDOW + '.cs']),
                scenarios={key: value[1:3] for key, value in rows.items()})


def load_index():
    text = INDEX.read_text(encoding='utf-8')
    require(hashlib.sha256(text.encode()).hexdigest() == INDEX_SHA256, 'baseline index digest changed')
    data = json.loads(text)
    require(data['revision'] == REVISION, 'wrong index revision')
    return data


def command_set(read, historical=False):
    """Inspect the dispatcher and all current requests handled before its switch."""
    text = read(HOST + '.cs')
    start = text.index('Task<Reply> DispatchAsync(')
    end = text.index('private static SlotInfo ProjectSlot', start)
    dispatch = text[start:end]
    commands = re.findall(r'\bcase\s+"([\w.-]+)"\s*:', dispatch)
    for route in re.findall(r'if \(request\.Command\?\.Method (.*?)\)', dispatch):
        commands.extend(re.findall(r'"([\w.-]+)"', route))
    branches = {'Mirror': 'MirrorCredential'}
    if not historical:
        branches.update(Channel='Channels', Settings='Settings')
    found = re.findall(r'if \(Is(\w+)Request\(request.Command\)\)', dispatch)
    require(sorted(found) == sorted(branches), 'dispatcher early branches changed')
    for kind, part in branches.items():
        guard = read(HOST + '.' + part + '.cs').split('bool Is' + kind + 'Request(', 1)[1].split(';', 1)[0]
        commands.extend(re.findall(r'"([\w.-]+)"', guard))
    require(len(set(commands)) == len(commands), 'duplicate dispatch command')
    return set(commands)


def check_routes(doc, read, commands, historical):
    routes = {}
    for group, words in re.findall(r'^- (\w+) \| (.+)$', doc, re.M):
        require(group not in routes, 'duplicate route ' + group)
        routes[group] = set(words.split())
        require(len(routes[group]) == len(words.split()), 'duplicate method in ' + group)
    session = read(SESSION)
    sent = set()
    for group, end in [('ReadOnly', 'Journaled'), ('Journaled', 'SessionOnly'), ('SessionOnly', 'RefreshAfter')]:
        section = session.split('bool ' + group + '(')[1].split('bool ' + end + '(')[0]
        labels = set(re.findall(r'"([\w.-]+)"', section))
        if group == 'Journaled':
            labels -= {'claim', 'claim-relative', 'track', 'release', 'relative'}
        require(labels == routes.get(group), 'wrong session route ' + group)
        sent.update(labels)
    require(commands - sent == routes.get('Dedicated') and sent <= commands, 'special session paths changed')
    require(commands - set(historical) == routes.get('Added') and set(historical) <= commands,
            'baseline command delta changed')
    for file, required in [('ViewModels/HostSession.Countdown.cs', ['confirm-idle']),
                           ('ViewModels/HostSession.Shutdown.cs', ['prepare-shutdown', 'shutdown']),
                           ('Views/WorkspaceTile.cs', ['sky-local'])]:
        for command in required:
            require('"' + command + '"' in read('Yomori.App/' + file), 'missing special command ' + command)


def verify(doc, index, reader=current):
    rows, owners = tables(doc)
    check = (HERE.parent / 'check_original_acceptance.py').read_text(encoding='utf-8-sig')
    require(re.search(r"^BASELINE\s*=\s*['\"]" + REVISION + r"['\"]", check, re.M), 'acceptance baseline mismatch')
    require(index['revision'] == REVISION and rows.keys() == index['scenarios'].keys(), 'scenario coverage changed')
    require(navigation(reader(WINDOW), reader(WINDOW + '.cs')) == index['navigation'], 'navigation changed')

    read = lru_cache(None)(lambda path: without_comments(reader(path)))
    declared = lru_cache(None)(lambda path: declarations(reader(path)))

    def check_ref(entry):
        for path, method in references(entry):
            require(method in declared(path), 'missing current declaration ' + path + '#' + method)

    coverage, resources, assignments = set(), set(), {}
    for key, (_, original, trial, now, domains, cases, state, expected) in rows.items():
        require([original, trial] == index['scenarios'][key], 'old trace changed ' + key)
        require(original != '—', 'missing original ' + key)
        check_ref(now)
        require(state in {'可查', '变更', '待证', '边界', '缺口'} and len(expected) >= 10, 'bad expectation ' + key)
        require(len(set(domains.split())) == len(domains.split()), 'duplicate resource ' + key)
        resources.update(domains.split())
        coverage.update(cases.split())
    require(coverage == {'A%02d' % n for n in range(1, 19)}, 'acceptance coverage changed')
    require(resources == owners.keys(), 'unresolved resources ' + str(sorted(resources ^ owners.keys())))
    for key, (_, owner, commands, _) in owners.items():
        require(len(list(references(owner))) == 1, 'need one owner ' + key)
        check_ref(owner)
        if commands == '-':
            continue
        for item in commands.split():
            command, scenario = item.split('@')
            require(command not in assignments, 'duplicate command ' + command)
            require(scenario in rows and key in rows[scenario][4].split(), 'bad command trace ' + item)
            assignments[command] = key
    actual = command_set(read)
    require(actual == assignments.keys(), 'dispatch mismatch ' + str(sorted(actual ^ assignments.keys())))
    check_routes(doc, read, actual, index['commands'])
    # A single, stale command list must not stand in for a client binding.
    shell = read('Yomori.App/ViewModels/HostPageModels.ShellCommands.cs')
    for action, command in [('Pause', 'pause-run'), ('Resume', 'resume-run')]:
        require(re.search(r'IWindowRunPanel\.' + action + r'\(\)\s*=>\s*_\s*=\s*ShellControlAsync\("' +
                          command + r'",\s*null\)', shell), 'wrong task control ' + action)
    for gap in ('C02', 'T08', 'G02'):
        require(rows[gap][6] == '缺口', 'unreviewed gap ' + gap)
    return len(rows), len(owners), len(assignments)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--history', action='store_true', help='also compare with the locally available fixed Git commit')
    args = parser.parse_args()
    doc, index = MANIFEST.read_text(encoding='utf-8'), load_index()
    if args.history:
        require(historical_index(tables(doc)[0]) == index, 'Git baseline mismatch')
        print('Git baseline verified:', REVISION)
    print('P0 source inventory: %s scenarios, %s resources, %s commands' % verify(doc, index))


if __name__ == '__main__':
    main()
