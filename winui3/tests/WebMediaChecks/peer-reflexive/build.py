"""Build a private test variant. Never write into production Go, Vue or dist."""
import os
import shutil
import subprocess
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
PION = ROOT / 'winui3/src/Yomori.WebMedia/pion'
ARCHIVE = HERE / 'obj' / str(time.time_ns())


def replace(text, old, new):
    if text.count(old) != 1:
        raise RuntimeError('Production entry changed, review the isolated adapter')
    return text.replace(old, new)


def build_go():
    ARCHIVE.mkdir(parents=True)
    print('Archive', ARCHIVE.relative_to(ROOT), flush=True)
    # Use the real parser, socket policy hooks and marker clock unchanged.
    # The independent gate and pipe entry point live only in this fixture.
    for name in ('go.mod', 'go.sum', 'sdp.go', 'transport.go', 'video.go',
                 'marker_clock_windows.go', 'marker_clock_other.go'):
        shutil.copyfile(PION / name, ARCHIVE / name)
    for name in ('gate.go', 'gate_test.go', 'main.go'):
        shutil.copyfile(HERE / name, ARCHIVE / name)
    (ARCHIVE / 'fixtures').mkdir()
    for name in ('black.gz', 'bright.gz'):
        shutil.copyfile(HERE.parent / 'fixtures' / name, ARCHIVE / 'fixtures' / name)
    env = dict(os.environ, GOTOOLCHAIN='local', GOWORK='off', GOPROXY='off', GOSUMDB='off',
               GOVCS='*:off', GOTELEMETRY='off', CGO_ENABLED='0')
    for cmd in (['go', 'test', '-mod=readonly', '-buildvcs=false', '-count=1', '-v', '.'],
                ['go', 'build', '-mod=readonly', '-buildvcs=false', '-trimpath', '-o', 'isolated.exe', '.']):
        if cmd[:2] == ['go', 'test']:
            with (ARCHIVE / 'tests.log').open('w', encoding='utf-8') as log:
                subprocess.run(cmd, cwd=ARCHIVE, env=env, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=120)
            print('PASS isolated Go tests', flush=True)
        else:
            subprocess.run(cmd, cwd=ARCHIVE, env=env, check=True, timeout=120)
    return ARCHIVE / 'isolated.exe'


if __name__ == '__main__':
    build_go()
