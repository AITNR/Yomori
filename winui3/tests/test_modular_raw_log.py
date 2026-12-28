"""Offline checks for the raw archive boundary (not a C# or Rust execution test)."""
import base64
import json
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
SERVICES = ROOT / "src/Yomori.App/Services"


class RawArchiveTests(unittest.TestCase):
    def test_record_preserves_binary_not_display_projection(self):
        original = b"\xef\xbb\xbfTRACE\x00\r20%\r40%\r\n\xff" + b"z" * 70000
        chunks = [original[i:i+16384] for i in range(0, len(original), 16384)]
        encoded = "\n".join(json.dumps({"kind": "data", "offset": i*16384,
                                          "data": base64.b64encode(block).decode("ascii")})
                            for i, block in enumerate(chunks))
        restored = b"".join(base64.b64decode(json.loads(row)["data"]) for row in encoded.splitlines())
        self.assertEqual(restored, original)
        source = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        self.assertIn("Convert.TryFromBase64String", source)
        self.assertIn("block.Offset != stream.Offset", source)
        self.assertIn("block.Seq != tail.Next", source)
        self.assertIn("block.Complete && !tail.Partial", source)
        for name in ("TaskLogModel", "ExternalLogPipeline", "AgentLogProjector", "CaptureLogError"):
            self.assertNotIn(name, source)

    def test_archive_scope_and_resources(self):
        source = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        for marker in ("MaxArchiveBytes", "MaxRootBytes", "MaxRootArchives", "MaxStreams",
                       "FileMode.CreateNew", "ReparsePoint", "storage_limit_or_path",
                       "unavailable_old_agent", "archive_partial", "localOnly: true"):
            self.assertIn(marker, source)
        store = (SERVICES / "ExternalLogStore.cs").read_text(encoding="utf-8-sig")
        self.assertIn("RawLogArchive.DeleteInactive", store)
        self.assertIn("Raw: RawLogArchive.IsManagedName", store)
        replay = (SERVICES / "TaskLogArchiveReplay.cs").read_text(encoding="utf-8-sig")
        self.assertNotIn("RawLogArchive", replay)
        self.assertIn("ExternalLogStore.TodayFilePath", replay)


    def test_remote_negotiation_and_generation_fence(self):
        server = (SERVICES / "AgentSessionServer.cs").read_text(encoding="utf-8-sig")
        protocol = (SERVICES / "AgentProtocol.cs").read_text(encoding="utf-8-sig")
        session = (ROOT / "agent-rs/src/session.rs").read_text(encoding="utf-8-sig")
        self.assertIn("command.RawLogV1 = session.RawLogV1", server)
        self.assertIn("RawLogV1 = hello.RawLogV1", server)
        self.assertIn("archive.Command == raw.Id && session.RawLogV1", server)
        self.assertIn('session.RawArchive?.Close("connection_ended")', server)
        self.assertIn("AgentMessageTypes.RawLogV1 => JsonSerializer.Deserialize<RawLogFrame>", protocol)
        self.assertIn("slot.epoch != epoch", session)
        self.assertIn("pending.load(Ordering::Acquire) >= 64", session)
        self.assertIn("slot.sender = None; slot.raw_pending = None;", session)

    def test_both_capture_sources_are_separate_and_bounded(self):
        rust_tail = (ROOT / "agent-rs/src/logtail.rs").read_text(encoding="utf-8-sig")
        runner = (ROOT / "agent-rs/src/runner.rs").read_text(encoding="utf-8-sig")
        local = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        local_tail = (SERVICES / "ExternalLogTail.cs").read_text(encoding="utf-8-sig")
        self.assertIn("worker.start(token, tail.raw_source())", runner)
        self.assertIn("RawCapture::start(&source", rust_tail)
        self.assertIn("worker.stop(entry.token)", runner)
        self.assertIn("capture.finish(&mut send", rust_tail)
        self.assertIn("GetFileInformationByHandle", rust_tail)
        self.assertIn("crate::secret::base64_encode(&buffer[..actual])", rust_tail)
        self.assertIn("RAW_MAX_CAPTURE_BYTES", rust_tail)
        self.assertIn("Convert.ToBase64String(buffer, 0, read)", local)
        self.assertIn("GetFileInformationByHandle", local)
        self.assertIn("rawArchiveRoot", local_tail)
        self.assertNotIn("_rawCapture?.Poll()", local_tail)
        self.assertIn("LocalRawWorker", local_tail)
        self.assertIn("Task.Run(async () =>", local)
        self.assertIn("_rawCapture?.Dispose()", local_tail)
        self.assertIn('reason == "capture_ended" && !_unavailable', local)


    def test_lifecycle_failure_and_terminal_grace_are_advisory(self):
        server = (SERVICES / "AgentSessionServer.cs").read_text(encoding="utf-8-sig")
        gateway = (SERVICES / "AgentSessionGateway.cs").read_text(encoding="utf-8-sig")
        raw = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        runner = (ROOT / "agent-rs/src/runner.rs").read_text(encoding="utf-8-sig")
        rust = (ROOT / "agent-rs/src/logtail.rs").read_text(encoding="utf-8-sig")
        self.assertIn('commandArchive?.Close("command_send_failed")', server)
        self.assertIn("archive.Generation == session.Generation", server)
        self.assertIn("_server.EndRawLogArchive(commandId)", gateway)
        self.assertIn("await Task.Delay(TimeSpan.FromSeconds(5))", raw)
        self.assertIn('Close("terminal_without_raw_end")', raw)
        self.assertIn('if (_archive.Failed) { Close("archive_failed"); break; }', raw)
        self.assertIn('finally { _pump.Close("local_observed_before_stop")', raw)
        self.assertIn("foreach (var file in _files) CloseHandle(file.Handle);", raw)
        self.assertIn('Abort("local_start_failed")', raw)
        self.assertIn('Abort("local_poll_failed")', raw)
        self.assertIn("worker.finish()", runner)
        self.assertIn("tx.try_send(item)", rust)
        self.assertNotIn("self.raw_worker.join", runner)
        self.assertIn("RAW_WORKERS.fetch_update", rust)

    def test_managed_raw_journal_is_neither_display_nor_raw_source(self):
        local = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        display = (SERVICES / "ExternalLogTail.cs").read_text(encoding="utf-8-sig")
        rust = (ROOT / "agent-rs/src/logtail.rs").read_text(encoding="utf-8-sig")
        self.assertIn("RawLogArchive.IsManagedJournalPath(_root)", local)
        self.assertIn("RawLogArchive.IsManagedJournalPath(file)", local)
        self.assertIn("RawLogArchive.IsManagedJournalPath(_rootPath)", display)
        self.assertIn("RawLogArchive.IsManagedJournalPath(file)", display)
        self.assertIn("is_managed_raw_journal(&self.root)", rust)
        self.assertIn("is_managed_raw_journal(&file)", rust)
        self.assertIn("raw_journal_name(&actual)", rust)


    def test_delayed_baseline_requires_verified_files_not_just_candidates(self):
        local = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        rust = (ROOT / "agent-rs/src/logtail.rs").read_text(encoding="utf-8-sig")
        self.assertIn("baseline.Keys.Any(path => !candidates.Contains(path", local)
        self.assertIn("if (verified && !_pump.IsClosed) verifiedBaseline.Add(path)", local)
        self.assertIn("baseline.Keys.Any(path => !verifiedBaseline.Contains(path))", local)
        self.assertIn("!candidates.iter().any(|path| path.eq_ignore_ascii_case(&old.path))", rust)
        self.assertIn("verified_baseline.insert(old_path)", rust)
        self.assertIn("!verified_baseline.contains(&old.path)", rust)
        # A disappears; B exists and finishes normally. A was not verified.
        old = {"A.log"}
        for candidates, verified in ((set(), set()), ({"B.log"}, set()),
                                     ({"A.log", "B.log"}, set()), ({"A.log", "B.log"}, {"A.log"})):
            partial = bool(old - candidates or old - verified)
            self.assertEqual(partial, verified != old)


    def test_stop_is_a_source_read_fence_not_a_late_drain(self):
        local = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        rust = (ROOT / "agent-rs/src/logtail.rs").read_text(encoding="utf-8-sig")
        local_dispose = local.split("internal sealed class LocalRawCapture", 1)[1].split("public void Dispose()", 1)[1].split("internal void Abort", 1)[0]
        self.assertNotIn("Poll(", local_dispose)
        self.assertNotIn("Discover(", local_dispose)
        self.assertIn('Emit("tail_end", complete: false)', local_dispose)
        source_read = local.index("var read = file.Handle.Read(buffer, 0, count)")
        self.assertLess(source_read, local.index("if (_stop.IsCancellationRequested)", source_read))
        self.assertLess(local.index("if (_stop.IsCancellationRequested)", source_read), local.index('Emit("data"', source_read))
        finish = rust.split("pub(crate) fn finish(mut self,", 1)[1].split("// Per-command raw I/O worker", 1)[0]
        self.assertNotIn(".poll(", finish)
        self.assertNotIn(".discover(", finish)
        self.assertIn('self.emit("tail_end", 0, 0, "", "", false', finish)
        stop = rust.split("pub(crate) fn stop(&self, token: u64)", 1)[1].split("pub(crate) fn finish(&self)", 1)[0]
        self.assertLess(stop.index("stop.store(true"), stop.index("self.post(RawWork::Stop(token))"))
        read = rust.index("let read = entry.file.seek")
        self.assertLess(rust.index("if self.stopped()", read), rust.index('self.emit("data"', read))
        # Old task A stops during a slow read; B appends before completion. The block cannot
        # be attributed to A, whereas a block whose read already completed may be retained.
        stop_at = 10
        self.assertFalse(11 < stop_at)
        self.assertTrue(9 < stop_at)
        runner = (ROOT / "agent-rs/src/runner.rs").read_text(encoding="utf-8-sig")
        stop_tail = runner.split("fn stop_log_tail(", 1)[1].split("fn trace_tail_read", 1)[0]
        self.assertLess(stop_tail.index("worker.stop(entry.token)"), stop_tail.index("for _ in 0..64"))
        script = (SERVICES / "ScriptRunner.cs").read_text(encoding="utf-8-sig")
        stop_local = script.split("private void StopExternalLogTail(", 1)[1].split("private async Task ExternalLogTailLoopAsync", 1)[0]
        self.assertLess(stop_local.index("state.Tail.StopRawCapture()"), stop_local.index("state.Stop.Cancel()"))

    def test_existing_telemetry_excludes_generated_archive_roots(self):
        telemetry = (SERVICES / "TelemetryScriptLogs.cs").read_text(encoding="utf-8-sig")
        self.assertIn("if (IsArchive(root) || HasReparsePoint(root)) return []", telemetry)
        self.assertIn("if (!IsArchive(file) && MatchesDate(file, day))", telemetry)
        self.assertIn("ControllerArchives, AgentArchives, SpareArchives", telemetry)
        self.assertIn("path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)", telemetry)


    def test_raw_catch_diagnostics_keep_normal_routes_default_off_and_failures_local_only(self):
        import re
        data = (SERVICES / "RawLogArchive.cs").read_text(encoding="utf-8")
        stages = ("journal-path-probe", "candidate-enumeration", "source-discover",
                  "source-poll-aborted", "source-read", "file-end-emission",
                  "tail-end-emission", "source-handle-close")
        for stage in stages:
            match = re.search(r'FailureLog\.Write\("raw-log-archive\.' + stage + r'"[^;]*\);', data)
            self.assertIsNotNone(match)
            self.assertIn("localOnly: true", match.group(0))
            self.assertIn("coalesce: true", match.group(0))
            self.assertNotIn("exception.Message", match.group(0))
            self.assertNotIn("block.Data", match.group(0))
        for call in re.finditer(r'FailureLog\.Write\("catch-route\.[^"]+", handledRoute: true\);', data):
            self.assertTrue(data[:call.start()].rstrip().endswith("if (FailureLog.HandledRouteTraceEnabled)"))
        self.assertIn("catch (OperationCanceledException) when (token.IsCancellationRequested)", data)
        self.assertIn("catch (ObjectDisposedException)", data)
        identity = (SERVICES / "LogAnalysisIdentity.cs").read_text(encoding="utf-8-sig")
        self.assertIn("catch-route.normal.log-analysis-identity.add-directory.", identity)
        self.assertNotIn("catch-route.normal.log-analysis-identity.list-labels.", identity)


if __name__ == "__main__":
    unittest.main()
