"""Check unittest collection before CI runs the original commands once."""
import argparse
import ast
from collections import Counter
from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import patch


class CollectionError(Exception):
    pass


def direct(path):
    # Importing an executable suite for discovery would hide a missing entry
    # point, an early exit or a filter supplied by the script itself.
    tree = ast.parse(path.read_bytes(), filename=str(path))
    if not any(isinstance(node, ast.If) and ast.unparse(node.test) in
               ("__name__ == '__main__'", "'__main__' == __name__") for node in tree.body):
        raise CollectionError('missing __main__ guard')

    class Collected(BaseException):
        pass

    def collect(runner, suite):
        # Stop after unittest applies argv and load_tests, before any fixtures.
        raise Collected(suite)

    with (
        patch.object(sys, 'argv', [str(path)]),
        patch.object(sys, 'path', [str(path.resolve().parent), *sys.path[1:]]),
        patch.object(unittest.defaultTestLoader, 'testNamePatterns', None),
        patch.object(unittest.defaultTestLoader, 'errors', []),
        patch.object(unittest.TextTestRunner, 'run', collect),
    ):
        try:
            runpy.run_path(str(path), run_name='__main__')
        except Collected as result:
            return result.args[0]
        except SystemExit as exc:
            raise CollectionError(f'exit {exc.code} before unittest') from exc
    raise CollectionError('entry point did not reach unittest')


def cases(suite):
    if isinstance(suite, unittest.TestSuite):
        for child in suite:
            yield from cases(child)
    else:
        yield suite


def check(path, pattern=None):
    if pattern is None:
        expected = {'__main__': path.name}
        suite = direct(path)
    else:
        expected = {file.stem: file.name for file in path.glob(pattern) if file.is_file()}
        if not expected:
            raise CollectionError(f'no files matching {pattern}')
        loader = unittest.TestLoader()
        argv = ['unittest', 'discover', '-s', str(path), '-p', pattern]
        with patch.object(sys, 'argv', argv), patch.object(sys, 'path', sys.path.copy()):
            try:
                suite = loader.discover(str(path), pattern=pattern)
            except SystemExit as exc:
                raise CollectionError(f'exit {exc.code} during discovery') from exc
        if loader.errors:
            raise CollectionError('; '.join(error.splitlines()[0] for error in loader.errors))

    counts = Counter()
    for case in cases(suite):
        cls = type(case)
        if cls.__module__ not in expected:
            raise CollectionError(f'unexpected test or loader error: {case.id()}')
        if not (getattr(cls, '__unittest_skip__', False) or
                getattr(getattr(case, case._testMethodName), '__unittest_skip__', False)):
            counts[cls.__module__] += 1
    empty = [name for module, name in expected.items() if not counts[module]]
    if empty:
        raise CollectionError('zero runnable tests: ' + ', '.join(empty))
    return counts.total()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('path', type=Path)
    parser.add_argument('--pattern', help='use unittest discovery in this directory')
    args = parser.parse_args(argv)
    try:
        count = check(args.path, args.pattern)
    except CollectionError as exc:
        print(f'{args.path}: {exc}', file=sys.stderr)
        return 1
    print(f'{args.path}: collected {count} runnable tests')
    return 0


if __name__ == '__main__':
    sys.exit(main())
