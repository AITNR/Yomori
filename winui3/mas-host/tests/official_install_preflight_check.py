"""Exercise the pinned upstream constructor with metadata only."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

HOST = Path(__file__).resolve().parents[1]
REPO = HOST.parents[1]
UPSTREAM_DIR = Path(os.environ.get("YOMORI_TEST_MAS_SOURCE", REPO / "upstream" / "mas")).resolve()
sys.path[:0] = [str(HOST), str(UPSTREAM_DIR)]
from yomori_official_preflight import preview

SDK = "5.10.0b2.dev6"
CANDIDATE = {"package": "auto-mas-maaend-adapter", "id": "maaend_adapter", "version": "1.0.0b1",
             "requiresDist": [f"auto-mas-core=={SDK}", "auto-mas-maafw-interface==0.5.0"]}
RETAINED = {"package": "auto-mas-maa-adapter", "id": "maa_adapter", "version": "1.0.0b2",
            "requiresDist": [f"auto-mas-core=={SDK}"]}


def run():
    base = {"mode": "official_install_preflight", "sdk": SDK,
            "candidate": CANDIDATE, "installed": [RETAINED]}
    sdk_mismatch = CANDIDATE | {"version": "0.1.1", "requiresDist": ["auto-mas-core>=5.10.0b2,<6"]}
    assert preview(base, UPSTREAM_DIR) == {
        "state": "input_ready", "package": CANDIDATE["package"], "id": CANDIDATE["id"],
        "version": CANDIDATE["version"], "sdk": SDK, "retained": 1,
    }
    assert preview(base | {"candidate": sdk_mismatch}, UPSTREAM_DIR)["state"] == "sdk_mismatch"
    assert preview(base | {"candidate": CANDIDATE | {"requiresDist": []}},
                   UPSTREAM_DIR)["state"] == "metadata_unknown"
    assert preview(base | {"installed": [RETAINED, RETAINED]}, UPSTREAM_DIR)["state"] == "input_rejected"
    assert preview(base | {"installed": [CANDIDATE | {"id": "other"}]}, UPSTREAM_DIR)["state"] == "input_rejected"
    assert preview(base | {"installed": [CANDIDATE | {"version": "1.0.0b2"}]},
                   UPSTREAM_DIR)["state"] == "input_rejected"
    assert preview(base | {"candidate": CANDIDATE | {"requiresDist": [
        f"auto-mas-core=={SDK}", "library @ https://example.invalid/library.whl"]}},
        UPSTREAM_DIR)["state"] == "input_rejected"
    altered = "5.10.0b2"
    assert preview(base | {"sdk": altered, "candidate": CANDIDATE | {"requiresDist": [
        f"auto-mas-core=={altered}"]}}, UPSTREAM_DIR)["state"] == "sdk_mismatch"
    assert preview(base | {"confirmedUninstalls": [RETAINED["package"]]},
                   UPSTREAM_DIR)["state"] == "input_rejected"
    assert preview(base | {"sources": ["https://example.invalid/simple/"]},
                   UPSTREAM_DIR)["state"] == "input_rejected"
    assert "app.core" not in sys.modules, "preflight must not load the business backend"

    # Repeat via the actual stdin/stdout bridge with just sealed-layout metadata.
    # All code imports come from the pinned SDK; no test plugin is installed.
    with tempfile.TemporaryDirectory(prefix="yomori-official-preflight-") as target:
        sandbox = Path(target)
        for relative in ("pyproject.toml", "uv.lock", "res/version.json", "res/version-plugins.json",
                         "plugins/auto_mas_core/pyproject.toml"):
            path = sandbox / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(UPSTREAM_DIR / relative, path)
        for script in ("yomori_upstream_catalog.py", "yomori_official_preflight.py"):
            shutil.copyfile(HOST / script, sandbox / script)
        before = {str(p.relative_to(sandbox)): p.read_bytes() for p in sandbox.rglob("*") if p.is_file()}
        output = subprocess.check_output(
            [sys.executable, "-B", "-X", "utf8", str(sandbox / "yomori_upstream_catalog.py")],
            input=json.dumps(base).encode("utf-8"), cwd=sandbox,
            env=os.environ | {"PYTHONPATH": os.pathsep.join(
                value for value in (str(UPSTREAM_DIR), os.environ.get("PYTHONPATH", "")) if value)},
            timeout=20,
        )
        result = json.loads(output)
        assert result == preview(base, UPSTREAM_DIR)
        after = {str(p.relative_to(sandbox)): p.read_bytes() for p in sandbox.rglob("*") if p.is_file()}
        assert before == after, "official preview must not write any files"
    print("AUTO-MAS official T06 preview: 10 cases, metadata-only bridge, and no writes passed")


if __name__ == "__main__":
    run()
