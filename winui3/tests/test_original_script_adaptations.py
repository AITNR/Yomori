"""Offline source checks and deterministic simulations. No builds, live cache, keys or HTTP."""
from dataclasses import dataclass, replace
from hashlib import sha256
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET


SRC = Path(__file__).resolve().parents[1] / "src"
APP = SRC / "Yomori.App"
HOST = SRC / "Yomori.Host"
DAY, LIMIT, CHUNK = 86400, 1024 * 1024, 192 * 1024


def read(path):
    return path.read_text(encoding="utf-8-sig")


@dataclass
class Schedule:
    configured: bool = True
    busy: bool = False
    started: int = 0
    desktop: int = 0
    hold: bool = False
    requests: int = 0

    def check(self, now, created, *, manual=False, version="a", age=0, live=True,
              pending=False, network_ready=True, current=True):
        if not self.configured or created <= 0 or not live or age > 45 or pending:
            return
        if not manual and self.hold and not network_ready:
            return
        self.hold = False
        if not manual and now - self.started < DAY and created <= self.desktop:
            return
        if not manual or created > self.desktop:
            self.desktop, self.started = max(self.desktop, created), now
        if self.busy:
            return
        if not network_ready:
            self.hold = True
            return
        if not current:
            return
        self.busy = True
        self.requests += 1


@dataclass(frozen=True)
class Asset:
    target: str
    rev: int
    size: int
    digest: str


def project(asset, parts, previous, *, trusted, current):
    # Simulate authenticated transport. Trust is an explicit outcome of the real package parser.
    if not current or not trusted or not 0 < asset.size <= LIMIT or asset.rev <= previous.rev:
        return previous
    data = bytearray()
    for header, offset, body in parts:
        if header != asset or offset != len(data) or offset >= asset.size:
            return previous
        if len(body) != min(CHUNK, asset.size - offset):
            return previous
        data.extend(body)
    if len(data) != asset.size or sha256(data).hexdigest() != asset.digest:
        return previous
    return asset


class ScriptAdaptationTests(unittest.TestCase):
    def test_host_is_only_update_owner_and_both_peers_pin_build_metadata(self):
        def items(project, name):
            path = SRC / project / (project + ".csproj")
            return ET.parse(path).findall(".//" + name)

        for name, owner in (("ScriptAdaptationPackage", "Yomori.Shared.Windows"),
                            ("ScriptAdaptationIconPackage", "Yomori.Shared.Windows"),
                            ("ScriptAdaptationUpdates", "Yomori.Host")):
            suffix = "Services/" + name + ".cs"
            self.assertIn(suffix, [i.get("Remove") for i in items("Yomori.App", "Compile")])
            owners = [p for p in ("Yomori.Shared.Windows", "Yomori.Infrastructure.Windows", "Yomori.Host")
                      for i in items(p, "Compile") if i.get("Include", "").endswith(suffix)]
            self.assertEqual(owners, [owner])
        for project in ("Yomori.App", "Yomori.Host"):
            metadata = [i for i in items(project, "AssemblyMetadata") if i.get("Include") == "YomoriAdaptationPublicKey"]
            self.assertEqual(len(metadata), 1)
            self.assertEqual(metadata[0].get("Value"), "$(YomoriAdaptationPublicKey)")
            self.assertIn("!=", metadata[0].get("Condition", ""))

    def test_trigger_and_network_boundaries(self):
        state = read(HOST / "HostState.cs")
        logic = read(HOST / "HostState.ScriptAdaptations.cs")
        self.assertIn("TickScriptAdaptations();", state)
        self.assertIn('case "adaptation-check": case "adaptation-part": return ScriptAdaptationRequest(id, c, peer);', state)
        self.assertIn("StopScriptAdaptations();", read(HOST / "HostState.Graphics.cs"))
        for token in ("_adaptations.Configured", "_frontends.TryGetValue", "ReadFrontend(peer) != stamp",
                      "_clock.GetElapsedTime(ui.Observed)", "TimeSpan.FromDays(1)", "FirstUnresolved.HasValue",
                      "_adaptationNetworkHold && _config.ProxyRecoveryPending", "_adaptationNetworkHold = false;",
                      "_adaptationNetworkHold = error is Yomori.Backend.Windows.ProxyRecoveryRequiredException;",
                      "_config.CheckCurrent();", "_config.WizardNetwork", "_adaptationStop.Token",
                      "if (_adaptationTask != null) return;", "_adaptationStop.Cancel();"):
            self.assertIn(token, logic)
        self.assertLess(logic.index("_adaptationStarted = _clock.GetTimestamp()"), logic.index("_config.WizardNetwork"))
        self.assertNotIn("UpdateCheckMode", logic)
        self.assertNotIn("ScriptMirror", logic)
        self.assertNotIn("await ", logic)
        self.assertNotIn(".Wait(", logic)

    def test_existing_validation_and_recovery_remain_in_path(self):
        updater = read(APP / "Services/ScriptAdaptationUpdates.cs")
        library = read(APP / "Services/ScriptAdaptationPackage.cs")
        icons = read(APP / "Services/ScriptAdaptationIconPackage.cs")
        for token in ("UpdateService.NetworkClient(network, allowAutoRedirect: false)", "Uri.UriSchemeHttps",
                      "ScriptAdaptationPackage.MaxBytes", "CheckRevision(package, _installed)", "ReadCache(BackupPath",
                      'ReadCache(IconCachePath + ".previous"', "LockCacheAsync(", "File.Replace(", "File.Move(",
                      "RequireRequestedNotModified(_etag)", "RequireRequestedNotModified(_iconEtag)",
                      "candidate.PayloadHash != current.PayloadHash", "CreateLinkedTokenSource(stop, network.Revoked)"):
            self.assertIn(token, updater)
        self.assertLess(updater.index("if (!IsConfigured)"), updater.index("var icons = CheckIconsAsync("))
        for token in ("key.KeySize != 256", "key.VerifyData(", "minimum <= version", "ValidateLibrary(library, baseline)"):
            self.assertIn(token, library)
        for token in ("ScriptAdaptationPackage.VerifyPayload(", "IsValidPng(png)", "revision <= 0"):
            self.assertIn(token, icons)
        for parser in (library, icons):
            self.assertIn("Envelope = bytes", parser)

    def test_session_and_page_projection(self):
        commands = read(APP / "ViewModels/HostSession.Commands.cs")
        self.assertIn('"adaptation-part"', commands.split("private static bool Journaled")[0])
        self.assertNotIn('"adaptation-check"', commands.split("private static bool SessionOnly")[0])
        self.assertIn('"adaptation-check"', commands.split("private static bool SessionOnly")[1].split("private static bool RefreshAfter")[0])
        projection = read(APP / "ViewModels/HostPageModels.ScriptAdaptations.cs")
        for token in ("session.SendForEpochAsync", "session.Current?.Position.Epoch == _epoch", "generation == _generation",
                      "part.Offset != offset", "part.Asset != asset", "part.Target != target", "part.Data?.Length",
                      "ScriptAdaptationPackage.MaxBytes", "ScriptAdaptationPackage.Read(", "ScriptAdaptationIconPackage.Read(",
                      "package.Library.Rev != library.Revision", "package.PayloadHash != library.PayloadHash",
                      "package.Revision != icons.Revision", "package.PayloadHash != icons.PayloadHash",
                      "_admitting = false;", "_stop.Cancel();", "_stop.Dispose();"):
            self.assertIn(token, projection)
        for token in ("UpdateNetworkSettings", "File.", "HttpClient", "ReadCache(", "WriteCache(", "TimeSpan.FromDays"):
            self.assertNotIn(token, projection)
        for file in ("SettingsPage.xaml.cs", "TaskEditorControl.ScriptCatalog.cs"):
            page = read(APP / "Views" / file)
            self.assertEqual(page.count("await App.PageModels.Adaptations.CheckAsync();"), 1)
            self.assertNotIn("ScriptAdaptationUpdates.", page)
            self.assertIn("Adaptations.Changed +=", page)
            self.assertIn("Adaptations.Changed -=", page)
        self.assertNotIn("CheckScriptAdaptations(", read(APP / "ViewModels/MainViewModel.UiProjection.cs"))

    def test_startup_manual_join_daily_and_next_desktop(self):
        s = Schedule()
        s.check(0, 10)
        s.check(1, 10, manual=True)
        self.assertEqual(s.requests, 1)
        s.busy = False
        s.check(100, 10, manual=True)
        s.busy = False
        s.check(DAY - 1, 10)
        self.assertEqual(s.requests, 2)
        s.check(DAY, 10)
        s.busy = False
        s.check(DAY + 1, 10)
        s.check(DAY + 2, 11)
        self.assertEqual(s.requests, 4)

    def test_unconfigured_stale_pid_and_pending_cannot_start(self):
        for manual in (True, False):
            s = Schedule(configured=False)
            s.check(0, 33, manual=manual)
            s.configured = True
            for created in (-1, 0):
                s.check(DAY, created, manual=manual)
            for kw in (dict(live=False), dict(age=46), dict(pending=True)):
                s.check(DAY, 33, manual=manual, **kw)
            self.assertEqual(s.requests, 0)

    def test_pending_proxy_blocks_both_paths_and_releases_without_version_change(self):
        for manual, elapsed in ((True, 3), (False, DAY)):
            s = Schedule()
            s.check(0, 30, network_ready=False)
            self.assertFalse(s.busy)
            s.check(1, 30, manual=True, network_ready=False)
            s.check(2, 31, version="b", network_ready=False)
            self.assertEqual(s.requests, 0)
            s.check(elapsed, 30, manual=manual, version="a")
            self.assertEqual((s.requests, s.hold), (1, False))

    def test_stale_config_is_not_a_proxy_recovery_hold(self):
        logic = read(HOST / "HostState.ScriptAdaptations.cs")
        self.assertNotIn("error is InvalidOperationException", logic)
        s = Schedule()
        s.check(0, 30, current=False)
        self.assertEqual((s.requests, s.hold), (0, False))
        s.check(1, 31)
        self.assertEqual(s.requests, 1)

    def test_bounded_chunk_reassembly_and_rejection_leave_previous_active(self):
        self.assertIn("ChunkBytes = 192 * 1024", read(SRC / "Yomori.Contracts/ScriptAdaptations.cs"))
        data = b"x" * LIMIT
        for target in ("library", "icons"):
            old = Asset(target, 8, 2, "old")
            new = Asset(target, 9, len(data), sha256(data).hexdigest())
            parts = [(new, offset, data[offset:offset + CHUNK]) for offset in range(0, LIMIT, CHUNK)]
            self.assertEqual(project(new, parts, old, trusted=True, current=True), new)
            for malformed in (parts[:-1], parts[::-1], parts + parts[:1],
                              [(new, 0, b"y" * CHUNK)] + parts[1:],
                              [(replace(new, target="wrong"), 0, data[:CHUNK])] + parts[1:]):
                self.assertEqual(project(new, malformed, old, trusted=True, current=True), old)
            for bad in (replace(new, rev=7), replace(new, rev=8), replace(new, size=0), replace(new, size=LIMIT + 1)):
                self.assertEqual(project(bad, parts, old, trusted=True, current=True), old)
            for trusted, current in ((False, True), (True, False)):
                self.assertEqual(project(new, parts, old, trusted=trusted, current=current), old)


if __name__ == "__main__":
    unittest.main()
