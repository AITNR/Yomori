"""Offline tests for the app-local CRT packaging boundary (#54)."""
from __future__ import annotations

import hashlib
import json
import struct
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import package_release
import vc_runtime
import verify_native_runtime


def pe_header(machine=0x8664, minor=52):
    data = bytearray(512)
    data[:2] = b"MZ"
    struct.pack_into("<I", data, 0x3C, 64)
    struct.pack_into("<4sH", data, 64, b"PE\0\0", machine)
    struct.pack_into("<HBB", data, 88, 0x20B, 14, minor)
    return bytes(data)


class RuntimeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.app = self.root / "app"
        self.app.mkdir()
        self.bridge = self.app / "ycn_rdp.dll"
        self.bridge.write_bytes(pe_header())
        self.bundle = self.root / "fixture.vsix"
        self.lock = json.loads(vc_runtime.LOCK.read_text(encoding="utf-8"))
        self.lock_path = self.root / "lock.json"
        self.files = {name: pe_header() + name.encode() for name in self.lock["files"]}
        pinned = patch.object(vc_runtime, "LOCK", self.lock_path)
        pinned.start()
        self.addCleanup(pinned.stop)

    def prepare(self, omit=None):
        with zipfile.ZipFile(self.bundle, "w") as z:
            for name, data in self.files.items():
                if name != omit:
                    z.writestr(self.lock["directory"] + name, data)
                self.lock["files"][name] = hashlib.sha256(data).hexdigest()
            z.writestr("other/x86/msvcp140.dll", b"wrong architecture")
            z.writestr(self.lock["directory"] + "concrt140.dll", b"unused")
        self.save_lock()

    def save_lock(self):
        self.lock["sha256"] = hashlib.sha256(self.bundle.read_bytes()).hexdigest()
        self.lock_path.write_text(json.dumps(self.lock), encoding="utf-8")

    def test_overwrites_old_runtime_and_only_stages_required_files(self):
        self.prepare()
        (self.app / "msvcp140.dll").write_bytes(b"old")
        vc_runtime.stage(self.app, self.bundle)
        self.assertEqual({p.name: p.read_bytes() for p in self.app.iterdir() if p != self.bridge}, self.files)

    def test_rejects_bundle_and_member_mismatch(self):
        self.prepare()
        self.bundle.write_bytes(self.bundle.read_bytes() + b"changed")
        with self.assertRaisesRegex(SystemExit, "再分发包 SHA-256"):
            vc_runtime.stage(self.app, self.bundle)
        self.lock["files"]["msvcp140.dll"] = "0" * 64
        self.save_lock()
        with self.assertRaisesRegex(SystemExit, "msvcp140.dll"):
            vc_runtime.stage(self.app, self.bundle)

    def test_no_system_fallback_on_missing_or_duplicate_file(self):
        self.prepare(omit="msvcp140.dll")
        with self.assertRaisesRegex(SystemExit, "缺失或重复"):
            vc_runtime.stage(self.app, self.bundle)
        self.prepare()
        with self.assertWarns(UserWarning), zipfile.ZipFile(self.bundle, "a") as z:
            z.writestr(self.lock["directory"] + "msvcp140.dll", b"duplicate")
        self.save_lock()
        with self.assertRaisesRegex(SystemExit, "缺失或重复"):
            vc_runtime.stage(self.app, self.bundle)

    def test_rejects_arm64_and_outdated_crt(self):
        self.files["msvcp140.dll"] = pe_header(machine=0xAA64)
        self.prepare()
        with self.assertRaisesRegex(SystemExit, "x64"):
            vc_runtime.stage(self.app, self.bundle)
        self.bridge.write_bytes(pe_header(minor=53))
        with self.assertRaisesRegex(SystemExit, "低于桥接要求"):
            vc_runtime.stage(self.app, self.bundle)

    def test_final_package_never_allows_external_crt(self):
        with patch.object(verify_native_runtime, "verify", return_value=([], {})) as verify:
            package_release._verify_native_runtime(self.app, self.app / "cap.json", clean_load=True)
        self.assertIs(verify.call_args.kwargs["allow_vc_runtime"], False)

    def test_delivery_checks_cover_both_formats_before_upload(self):
        workflow = Path(__file__).resolve().parents[2] / ".github/workflows/build.yml"
        before_upload, upload, _ = workflow.read_text(encoding="utf-8").partition("\n          name: app-package\n")
        self.assertTrue(upload)
        stages = [line for line in before_upload.splitlines() if "stage_shared_rdp.ps1 -Verify" in line]
        for mode in ("-VerifyDir $app", "-VerifyZip"):
            self.assertTrue(any(mode in line and "-VerifyVcRuntime" in line for line in stages), mode)
        self.assertIn("vc_runtime_smoke.exe", before_upload)


if __name__ == "__main__":
    unittest.main()
