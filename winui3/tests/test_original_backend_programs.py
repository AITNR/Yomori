"""Offline selection, scope and failure checks. No host, device, or approval is needed."""
import ast
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import uuid
import xml.etree.ElementTree as ET

import backend_programs as programs


HERE = Path(__file__).resolve().parent


class BackendProgramsTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        base = Path(scratch.name).resolve()
        env = patch.dict(os.environ, LOCALAPPDATA=str(base))
        env.start()
        self.addCleanup(env.stop)
        self.worker = base / "worker"
        self.helper = base / "program-fixture" / "HostProgramFixture.exe"
        self.server = base / "backend" / "server" / "Yomori.Host.exe"
        self.client = base / "backend" / "client" / "Yomori.Control.exe"
        self.root = base / "Yomori" / "HostWorkspaces" / uuid.uuid4().hex
        self.scripts = self.root / "scripts"
        for file in (self.helper, self.server, self.client, self.scripts / "fixture.flag"):
            file.parent.mkdir(parents=True)
            file.touch()
        self.worker.mkdir()
        for image in (self.worker / "HostWorker.exe", self.scripts / "HostWorker.exe", self.scripts / "FirstStep.exe"):
            image.write_bytes(b"non-executable test bytes")
        self.command = [str(self.server), "--workspace", self.root.name]

    def select(self, *flags, names=("HostWorker.exe",)):
        return programs._selection(self.command + list(flags), self.client, self.root, self.worker, names)

    def test_only_explicit_names_and_exact_scope_are_sent_for_review(self):
        (self.scripts / "Unselected.exe").write_bytes(b"unrelated")
        for flags, scope in [(["--allow-local"], "local"), (["--allow-agent"], "agent"),
                             (["--allow-agent", "--allow-local"], "local-agent")]:
            with self.subTest(scope=scope):
                self.assertEqual(self.select(*flags, "--allow-graphics"),
                                 [str(self.helper), self.root.name, scope, "HostWorker.exe"])
        self.assertEqual(self.select("--allow-local", names=("HostWorker.exe", "FirstStep.exe"))[-2:],
                         ["HostWorker.exe", "FirstStep.exe"])

    def test_reject_unscoped_empty_duplicate_unknown_or_changed_images(self):
        with self.assertRaises(ValueError):
            self.select("--allow-agent-replay")
        for names in [(), ("HostWorker.exe",) * 2, ("../HostWorker.exe",), ("Other.exe",), ("*.exe",)]:
            with self.assertRaises(ValueError):
                self.select("--allow-local", names=names)
        (self.scripts / "FirstStep.exe").write_bytes(b"different test bytes")
        with self.assertRaises(ValueError):
            self.select("--allow-local", names=("HostWorker.exe", "FirstStep.exe"))

    def test_refuse_mismatched_workspace_full_ui_or_missing_fixture(self):
        with self.assertRaises(ValueError):
            self.select("--allow-local", "--workspace", self.root.name)
        self.command[2] = uuid.uuid4().hex
        with self.assertRaises(ValueError):
            self.select("--allow-local")
        self.command[2] = self.root.name
        ui = self.server.parent.parent / "Yomori.exe"
        ui.touch()
        with self.assertRaises(ValueError):
            self.select("--allow-local")
        ui.unlink()
        self.helper.unlink()
        with self.assertRaisesRegex(RuntimeError, "GitHub Actions verify-host-split"):
            self.select("--allow-local")

    def test_marker_and_hardlink_checks(self):
        marker = self.scripts / "fixture.flag"
        marker.write_bytes(b"busy")
        with self.assertRaises(ValueError):
            self.select("--allow-local")
        marker.write_bytes(b"")
        os.link(self.scripts / "HostWorker.exe", self.scripts / "alias")
        with self.assertRaises(ValueError):
            self.select("--allow-local")

    def test_refusal_and_malformed_response_never_launch_or_leak_output(self):
        with patch.object(programs.subprocess, "Popen") as launch, patch.object(programs.subprocess, "run") as review:
            for code, data in [(3, b"refused"), (0, b"short"), (0, bytes(16))]:
                review.return_value = subprocess.CompletedProcess([], code, data)
                with self.assertRaisesRegex(RuntimeError, "^HostProgramFixture refused the isolated worker selection$"):
                    programs.start_approved_host(self.command + ["--allow-local"], client=self.client,
                        workspace_root=self.root, worker=self.worker, programs=("HostWorker.exe",))
                self.assertEqual(review.call_args.kwargs["stdout"], subprocess.PIPE)
                self.assertNotIn(programs._APPROVAL, review.call_args.kwargs["env"])
            launch.assert_not_called()

    def test_unapproved_boot_scrubs_inherited_scope_and_validates_ready_identity(self):
        env = {programs._APPROVAL.lower(): "unused", "KEEP": "yes"}
        with patch.object(programs.subprocess, "Popen") as launch:
            child = launch.return_value
            child.pid = 18
            child.stdout.readline.return_value = f"ready pid=18 workspace={self.root.name} epoch=ok\n"
            self.assertIs(programs.start_unapproved_host(self.command, env=env), child)
            self.assertEqual(launch.call_args.kwargs["env"], {"KEEP": "yes"})
            self.assertEqual(len(env), 2)
            child.stdout.readline.return_value = "ready pid=99 workspace=other epoch=wrong\n"
            child.poll.return_value = None
            with self.assertRaises(RuntimeError):
                programs.start_unapproved_host(self.command, env=env)
            child.kill.assert_called_once()
            child.wait.assert_called_once_with(10)

    def test_private_environment_is_cleared_even_when_spawn_fails(self):
        child = {programs._APPROVAL: object()}
        with patch.object(programs.subprocess, "Popen", side_effect=OSError), self.assertRaises(OSError):
            programs._launch(self.command, child)
        self.assertFalse(child)

    def test_test_only_project_links_production_review_and_pins_worker_payload(self):
        project = HERE / "HostProgramFixture"
        config = ET.parse(project / "HostProgramFixture.csproj")
        self.assertEqual({item.get("Link") for item in config.iter("Compile")},
                         {"HostState.ProgramApprovals.cs", "HostMigrationStorage.cs"})
        self.assertEqual({item.get("LogicalName") for item in config.iter("EmbeddedResource")},
                         {"HostWorker.exe", "HostWorker.dll", "HostWorker.deps.json", "HostWorker.runtimeconfig.json"})
        source = (project / "Program.cs").read_text(encoding="utf8")
        for call in ("OfferPrograms(", "ConfirmPrograms(", "Workspace.InspectProgram", "GetManifestResourceStream"):
            self.assertIn(call, source)
        for forbidden in ("MigrationStorage.Seal(", "AuthorizeInstalledPrograms(", "Console.Write", "Yomori.exe"):
            self.assertNotIn(forbidden, source)
        for name in programs._WORKERS:
            self.assertIn(f'"{name}"', source)

    def test_recovery_and_notification_cases_remain_separate(self):
        source = (HERE / "check_backend.py").read_text(encoding="utf8")
        tree = ast.parse(source)
        calls = [node for node in ast.walk(tree) if isinstance(node, ast.Call) and isinstance(node.func, ast.Name)]
        combinations = {tuple(ast.literal_eval(k.value) for k in node.keywords)
                        for node in calls if node.func.id == "set_task_notifications"}
        self.assertTrue({(False, True), (True, False)} <= combinations)
        self.assertIn('"notify_local_task_done"', source)
        self.assertIn('"NotifyLocalTaskDone"', source)
        self.assertIn('boot(programs=())', source)
        self.assertIn('boot(False, programs=WORKER)', source)
        self.assertEqual(sum(node.func.id == "start_approved_host" for node in calls), 2)


if __name__ == "__main__":
    unittest.main()
