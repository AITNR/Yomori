"""Compare the WinUI session with Host command declarations without starting either process."""

import re
import unittest
from pathlib import Path


SRC = Path(__file__).resolve().parents[2] / "src"
VM = SRC / "Yomori.App" / "ViewModels"
HOST = SRC / "Yomori.Host"


def read(path):
    return path.read_text(encoding="utf-8-sig")


def section(text, start, end):
    return text.split(start, 1)[1].split(end, 1)[0]


def methods(text):
    return set(re.findall(r'"([a-z][a-z0-9.-]*)"', text))


class SessionContract(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.session = read(VM / "HostSession.cs")
        cls.command = read(VM / "HostSession.Commands.cs")
        cls.reads = methods(section(cls.command, "bool ReadOnly(", "bool Journaled("))
        cls.durable = methods(section(cls.command, "bool Journaled(", "bool SessionOnly("))
        cls.transient = methods(section(cls.command, "bool SessionOnly(", "bool RefreshAfter("))

    def test_host_writes_have_a_journal(self):
        dispatch = section(read(HOST / "HostState.cs"), "switch (c.Method)", "private static SlotInfo ProjectSlot")
        writes = set()
        for match in re.finditer(r'((?:case +"[a-z.-]+":[ ]*)+)return Write[(]id, c,', ' '.join(dispatch.split())):
            writes.update(methods(match.group(1)))
        self.assertTrue({"start", "task-edit", "update-download", "read-notice", "settings"} <= writes)
        for part, name in [("Channels", "channel-apply"), ("AgentRepair", "repair-agent")]:
            self.assertIn("Save(entry", read(HOST / f"HostState.{part}.cs"))
            writes.add(name)
        self.assertFalse(writes - self.durable)
        self.assertFalse(writes & (self.reads | self.transient))
        self.assertFalse(self.reads & (self.durable | self.transient))

    def test_temporary_operations_and_index(self):
        settings = section(read(HOST / "HostState.Settings.cs"), "bool IsSettingsRequest(", ";")
        self.assertFalse(methods(settings) - self.transient)
        self.assertTrue({"mirror-credential", "channel-prompt", "findings", "surface-mute"} <= self.transient)
        self.assertIn("c.Target != view.ShutdownBatch", self.command)
        pending = read(VM / "HostSession.Pending.cs")
        self.assertIn("record Pending(Guid Operation, Guid Epoch, bool Accepted)", pending)
        store = section(pending, "class PendingStore", "private void ClearPending")
        for name in ("Command", "ChannelAction", "MirrorCredential", "Gesture", "TaskEdit", "JsonSerializer"):
            self.assertNotIn(name, store)
        self.assertIn("flushToDisk: true", store)

    def test_read_api_and_shutdown(self):
        pages = ' '.join(read(path) for path in VM.glob("HostPageModels*.cs"))
        reads = set(re.findall(r'[.]QueryAsync[(]new(?: Command)?[(]"([a-z.-]+)"', pages))
        self.assertFalse(reads - self.reads)
        self.assertFalse({"prepare-shutdown", "shutdown"} & (self.reads | self.durable | self.transient))
        shutdown = read(VM / "HostSession.Shutdown.cs")
        order = [shutdown.index(marker) for marker in ('new("prepare-shutdown")', 'var frozen = await RefreshCoreAsync(',
                 'new("shutdown")', "await witness.ConfirmExitAsync(", "_halted = true")]
        self.assertEqual(order, sorted(order))
        self.assertNotIn("shutdown", self.session.split("private async Task StopWatchingAsync", 1)[1])

    def test_only_the_session_can_prove_idle(self):
        guard = read(VM / "HostSession.Countdown.cs")
        self.assertNotIn("confirm-idle", self.reads | self.durable | self.transient)
        self.assertIn('new("confirm-idle", Target: batch, Instance: observation), epoch, timeout.Token', guard)
        self.assertIn("view.ShutdownBatch, view.AutoExitBatch", guard)
        self.assertIn("HasDrafts || _pending != null || view.Unresolved != null", guard)
        self.assertIn("reply.Position.Epoch != epoch", guard)
        self.assertIn('reply.Error?.Code == "stale"', guard)
        self.assertIn("ValidateSnapshot(fresh, view)", guard)
        self.assertIn("_attempts < 3", guard)
        self.assertIn("!TaskEditorWire.ValidEnvelope(c)", self.command)
        self.assertIn("legacy-stats", self.reads)

    def test_no_autolaunch_in_watch_and_no_legacy_executor(self):
        watch = section(self.session, "private async Task WatchAsync", "private bool Closing")
        self.assertIn('new("changes", After: after)', watch)
        self.assertNotIn("AttachAsync", watch)
        self.assertNotIn("StartAsync", watch)
        self.assertIn("_gate.Wait(0)", watch)
        all_code = ' '.join(read(p) for p in VM.glob("HostSession*.cs"))
        for entry in ("MainViewModel", "WorkspaceWindow", "RunOwner", "Process.Kill(", "Process.GetProcessesByName"):
            self.assertNotIn(entry, all_code)
        self.assertIn("Client.ReadObservedSnapshotAsync(ct)", all_code)
        self.assertIn("Client.SendAsync(command, epoch, ct)", all_code)
        self.assertIn("dispatcher.TryEnqueue", all_code)

    def test_launch_allowlist_matches_host(self):
        entry = read(HOST / "Program.cs")
        launch = read(VM / "HostSession.Launch.cs")
        host_grants = set(re.findall(r'"(--allow-[a-z-]+)"', entry))
        allowed = section(launch, "grants.Any(", "throw new InvalidOperationException")
        self.assertEqual(host_grants, set(re.findall(r'"(--allow-[a-z-]+)"', allowed)))
        for field in ("YOMORI_WORKSPACE_MCP_TOKEN", "YOMORI_WORKSPACE_MCP_PORT"):
            self.assertIn(f'start.Environment.Remove("{field}")', launch)
        self.assertNotIn("Environment.SetEnvironmentVariable", launch)
        windows = read(VM / "HostSession.Windows.cs")
        startup = section(windows, "Task<Attachment> AttachAsync", "Process.Start(info)")
        self.assertEqual(startup.count("PipeExists()"), 2)
        self.assertIn("WorkspaceLaunchStore.Matches", startup)
        self.assertIn("ProductVersion != LocalPipe.Build", startup)
        self.assertIn("!LockAvailable(false)", startup)


if __name__ == "__main__":
    unittest.main()
