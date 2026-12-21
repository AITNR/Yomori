"""Compare the bridge with the actual pinned AUTO-MAS SDK, without running any plugin."""
from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

_HERE = Path(__file__).resolve().parent
_REPO = _HERE.parents[2]
sys.path.insert(0, str(_HERE.parent))
if (_REPO / "upstream/mas/app").is_dir():
    sys.path.insert(0, str(_REPO / "upstream/mas"))

from yomori_upstream_catalog import evaluate

SDK = "5.10.0b2.dev6"
MAAEND = "auto-mas-maaend-adapter"


def candidate(name, release, installed=None, *, identity="fixture_adapter",
              local_identity=None, local_name=None, requires=None):
    return {
        "package": name,
        "id": identity,
        "version": release,
        "installedPackage": local_name or name,
        "installedId": identity if local_identity is None else local_identity,
        "installedVersion": installed,
        "requiresDist": requires if requires is not None else [f"auto-mas-core=={SDK}"],
    }


def main():
    cases = [
        (candidate(MAAEND, "1.0.0b1", "1.0.0.dev1", identity="maaend_adapter",
                   requires=[f"auto-mas-core=={SDK}", "auto-mas-maafw-interface==0.5.0"]), (True, "match")),
        (candidate("auto-mas-maaend-market", "0.1.1", identity="maaend_adapter",
                   requires=["auto-mas-core<6,>=5.10.0b2", "auto-mas-maafw-interface<0.4,>=0.3.0"]),
         (False, "mismatch")),
        (candidate("auto-mas-numeric", "1.0.10", "1.0.9"), (True, "match")),
        (candidate("auto-mas-rc", "1.0.0rc1", "1.0.0"), (False, "match")),
        (candidate("auto-mas-equal", "1.0", "1.0.0"), (False, "match")),
        (candidate("auto-mas-id", "2.0", "1.0", local_identity="other"), (False, "match")),
        (candidate("auto-mas-package", "2.0", "1.0", local_name="auto-mas-other"), (False, "match")),
        (candidate("auto-mas-normalized", "2.0", "1.0", local_name="AUTO_MAS_NORMALIZED"), (True, "match")),
        (candidate("auto-mas-not-installed", "2.0"), (False, "match")),
        (candidate("auto-mas-invalid", "latest", "1.0", requires=["unknown format"]), (False, "unknown")),
        (candidate("auto-mas-mismatch", "1.0", requires=["auto-mas-core==5.10.0b2"]), (False, "mismatch")),
        (candidate("auto-mas-marker", "1.0", requires=["auto-mas-core==6 ; python_version < '3'"]), (False, "unknown")),
        (candidate("auto-mas-range", "1.0",
                   requires=["auto-mas-core>=5.10.0b2.dev5", "auto-mas-core<6"]), (False, "match")),
    ]
    payload = {"sdk": SDK, "rows": [row for row, _ in cases]}
    expected = {row["package"]: {"update": update, "sdk": sdk} for row, (update, sdk) in cases}
    observed = evaluate(payload)
    assert {key: {field: value[field] for field in ("update", "sdk")}
            for key, value in observed.items()} == expected
    assert observed[MAAEND]["channel"] == "preview"
    assert observed["auto-mas-maaend-market"]["channel"] == "stable"
    assert observed["auto-mas-rc"]["installedComparison"] == "older"
    assert observed["auto-mas-equal"]["installedComparison"] == "equal"
    assert observed["auto-mas-id"]["installedComparison"] == "unknown"
    output = subprocess.check_output(
        [sys.executable, "-B", "-X", "utf8", str(_HERE.parent / "yomori_upstream_catalog.py")],
        input=json.dumps(payload).encode("utf-8"),
        timeout=15,
    )
    assert json.loads(output) == observed
    print(f"AUTO-MAS catalog bridge: {len(cases)} SDK cases, 5 channel/comparison checks and stdin/stdout protocol passed")


if __name__ == "__main__":
    main()
