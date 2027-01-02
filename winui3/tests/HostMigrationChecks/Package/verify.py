"""Recheck the upgrade driver's untouched candidate with the linked Host migration code."""
import os
from pathlib import Path
import subprocess
import sys

if __name__ == '__main__':
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

import check_original_delivery as delivery
from check_workspace_ui import hosted_scratch


PROJECT = Path(__file__).resolve().parents[1] / 'HostMigrationChecks.csproj'


def verify():
    scratch = hosted_scratch()
    candidate = scratch / 'candidate'
    evidence = scratch.parent / 'original-delivery.json'
    delivery.require(candidate.resolve(strict=True) == candidate and evidence.resolve(strict=True) == evidence,
                     'redirected candidate or evidence')
    entries = list(candidate.iterdir())
    delivery.require(all(path.resolve(strict=True) == path for path in entries), 'redirected package')
    manifest = delivery.read_manifest(evidence)
    package = delivery.verify(candidate, manifest, os.environ)
    names = delivery.package_names(package['version'])
    portable = candidate / names['portable']
    root = portable.with_suffix('')
    delivery.require({path.name for path in entries} == {*names.values(), 'app-package.zip', 'verified.json', root.name}
                     and root.is_dir(), 'unexpected candidate layout')
    for name in ('Yomori.exe', 'Yomori.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'):
        path = root / name
        delivery.require(path.resolve(strict=True) == path and path.is_file() and path.stat().st_size > 0,
                         'missing candidate component')

    # The trusted digest comes from this build's separate receipt, never from hashing the input alone.
    trusted = manifest['files'][portable.name]['sha256']
    subprocess.run(['dotnet', 'run', '--project', str(PROJECT), '--configuration', 'Release', '--',
                    '--verify-package', str(portable), trusted, str(root)], check=True)


if __name__ == '__main__':
    try:
        delivery.require(len(sys.argv) == 1, 'unexpected arguments')
        verify()
    except (KeyError, OSError, TypeError, ValueError, subprocess.CalledProcessError) as error:
        raise SystemExit(f'Offline package verification failed ({type(error).__name__})') from None
