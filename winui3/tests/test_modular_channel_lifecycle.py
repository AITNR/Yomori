"""Offline characterizations of existing channel safeguards, not live RDP tests.

Inspect the relevant C# blocks only. A TCP connection, a command and a host
run have different identities. These checks do not assume every ACK carries
a connection generation, or that a disconnect request completed teardown.
"""

from functools import cache
from pathlib import Path
import re
import threading
import unittest


APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"


@cache
def source(name):
    directory = "ViewModels" if name.startswith("MainViewModel") else "Services"
    text = (APP / directory / f"{name}.cs").read_text(encoding="utf-8-sig")
    return re.sub(r"//[^\n]*|/\*.*?\*/", "", text, flags=re.S)


def session_lifecycle_source():
    # Guards inspect the implementation used by the facade, including its real factory.
    return source("ChannelSessionRegistry") + "\n" + source("ChannelGatewayFactory")


def block(text, header):
    """Use the production files' own-line braces and matching indentation."""
    _, found, rest = text.partition(header)
    if not found:
        raise AssertionError(f"Missing declaration or guard: {header}")
    match = re.match(r"[^{};]*^([ \t]*)\{[ \t]*\n(.*?)^\1\}", rest, re.M | re.S)
    if not match:
        raise AssertionError(f"Missing block after {header}")
    return match[2]


def after_block(text, header):
    _, found, rest = text.partition(header)
    if not found:
        raise AssertionError(f"Missing declaration or guard: {header}")
    match = re.match(r"[^{};]*^([ \t]*)\{[ \t]*\n(.*?)^\1\}", rest, re.M | re.S)
    if not match:
        raise AssertionError(f"Missing block after {header}")
    return rest[match.end():]


def compact(text):
    return " ".join(text.split())


class CloseFenceMemory:
    def __init__(self):
        self._condition = threading.Condition()
        self._completed = False
        self._cancelled = False
        self._closing_thread = None
        self.rebind_waited = threading.Event()
        self.completion_waited = threading.Event()

    def begin_close(self):
        with self._condition:
            self._closing_thread = threading.get_ident()

    def wait(self, timeout):
        with self._condition:
            self.rebind_waited.set()
            if self._cancelled:
                return "cancelled"
            if self._completed:
                return "completed"
            if self._closing_thread == threading.get_ident():
                return "reentrant"
            self._condition.wait(timeout)
            if self._cancelled:
                return "cancelled"
            if self._completed:
                return "completed"
            if self._closing_thread == threading.get_ident():
                return "reentrant"
            return "pending"

    def wait_for_completion(self, timeout):
        with self._condition:
            if self._completed or self._closing_thread == threading.get_ident():
                return True
            self.completion_waited.set()
            self._condition.wait(timeout)
            return self._completed or self._closing_thread == threading.get_ident()

    def cancel_waiters(self):
        with self._condition:
            self._cancelled = True
            self._condition.notify_all()

    def complete(self):
        with self._condition:
            self._completed = True
            self._condition.notify_all()


class ChannelLifecycleChecks(unittest.TestCase):
    def ordered(self, text, *steps):
        code = compact(text)
        offset = 0
        for step in steps:
            pos = code.find(step, offset)
            self.assertGreaterEqual(pos, 0, f"Missing or out of order: {step}")
            offset = pos + len(step)

    def test_remote_check_queries_task_and_validates_the_referenced_payload(self):
        gate = source("ChannelReadinessProbe")
        check = block(gate, " CheckTarget(")
        payload = block(gate, "bool RemotePayloadExists(")
        self.assertIn('RunCommand("schtasks", $"/query{remoteOption}', check)
        self.assertIn("ReadLogonTask(result.Detail, target.AgentPort,", check)
        self.assertIn("validPath = RemotePayloadExists(address, command, target.TaskChannelId);", check)
        self.ordered(payload, '"agent"', '"agent_b"', '"Yomori"', "return false;", "IsRustAgentPayload(exe, channelId)")
        self.assertNotRegex(check + payload, r"(?i)/(create|change|delete|run)\b|"
                            r"\b(RepairLocal|DeployAgent|RegisterAgentAutoStartForGate|GetOrCreate)\(")
        task = block(source("AgentTaskInspection"), " ReadLogonTask(")
        self.ordered(task, "MatchesEndpoint(", "LogonTriggerMissing", "LogonTriggerDisabled",
                     "EndpointMismatch", "CommandMissing", "return new(LogonTaskProblem.None, command)")

    def test_repair_is_local_and_returns_to_the_original_target_checks(self):
        repair = block(source("ChannelAgentDeployment"), "string RepairLocal(")
        self.ordered(repair, "if (!gap.IsLocal) continue;", "if (!RdpTargets.IsLocal(RdpTargets.Normalize(target.Host)) || gap.Ready) continue;", "targets.Add(", "if (targets.Count == 0) return",
                     "DeployAgent(", "RegisterAgentAutoStartForGate(targets)")
        vm = source("MainViewModel")
        gate = block(vm, "Task<bool> EnsureChannelAgentsAsync(")
        self.assertIn('_agentPreflight.EnsureAsync(channels, allowInteractiveRepair, current, snapshot, included: included)', gate)
        preflight = (APP / 'Application/Runs/AgentPreflight.cs').read_text(encoding='utf-8-sig')
        gate = block(preflight, 'Task<AgentReadiness> EnsureAsync(')
        self.ordered(gate, 'original = Capture()', '_gate.WaitAsync(cancellation)', 'if (!await StillCurrent())',
                     'while (true)', 'finally { if (entered) _gate.Release(); }')
        self.ordered(gate, 'var live = Capture();', 'ReferenceEquals(before.Original, after.Original)', 'before.Target == after.Target',
                     'targets = original.Where((_, index) => included?.Invoke(selected[index].Id) != false)',
                     '.Select(item => item!.Value.Target).Distinct().ToArray();')
        loop = block(gate, 'while (true)')
        self.ordered(loop, 'targets.Select(CheckChannelAgentAsync)', 'checks.Where(check => !check.Ready)',
                     'if (!await StillCurrent())', 'gaps = gaps.Where(gap => targets.Contains(gap.Channel))',
                     'if (gaps.Length == 0) return AgentReadiness.Ready;',
                     'if (!allowInteractiveRepair) return AgentReadiness.Missing;', 'gap.IsLocal && RdpTargets.IsLocal(',
                     'if (!Valid()) return;', 'prompt = gaps.All(gap => targets.Contains(gap.Channel))',
                     'effects.Confirm(gaps, previous)', 'await prompt;', 'if (!await StillCurrent())',
                     'if (choice != AgentChoice.Repair) continue;', 'if (local.Length == 0)',
                     'if (!Valid()) return;', 'var remaining = local.Where(gap => targets.Contains(gap.Channel))',
                     'remaining.Length == 0 ? Task.FromResult(previous) : effects.Repair(remaining)', 'previous = await repair;',
                     'if (!await StillCurrent()) return AgentReadiness.Stale;')
        self.assertNotRegex(loop.split('previous = await repair;', 1)[1], r'return AgentReadiness.Ready|\bbreak\b')
        adapter = source('MainViewModel.AgentEffects')
        self.ordered(adapter, 'ReferenceEquals(live, channel)', 'GetAgentTarget(live) != target',
                     'AgentStartGate.CheckTarget(target)', 'DialogHelper.ShowMessageAsync(',
                     'ContentDialogResult.Primary && localGaps', 'AgentStartGate.RepairLocal(local)')
        self.assertNotIn('DialogHelper', preflight)
        mcp = block(vm, " ConnectChannelFromMcpAsync(")
        self.ordered(mcp, "target = GetAgentTarget(channel)", "allowInteractiveRepair: false",
                     "Config.Rdp.Channels.Contains(channel)", "GetAgentTarget(channel) == target",
                     "ReferenceEquals(channel, Config.Rdp.Channels.FirstOrDefault(", "TryConnectChannelFromMcp(channel,")

    def assert_readiness_deployment_boundaries(self, gate, probe, deploy, service, vm):
        self.assertIn("internal static Check CheckTarget(Target target) => ChannelReadinessProbe.CheckTarget(target);", compact(gate))
        self.assertIn("internal static string RepairLocal(IReadOnlyList<Check> gaps) => ChannelAgentDeployment.RepairLocal(gaps);", compact(gate))
        self.assertIn("=> ChannelReadinessProbe.CheckReadiness(targetHost, targetUser, credentialSaved, bridgePath);", compact(service))
        self.assertNotIn("RemotePayloadExists(", gate)
        display = block(probe, "RdpReadiness CheckReadiness(")
        self.ordered(display, "RdpTargets.Normalize(targetHost)", "RdpTargets.IsLocal(host)",
                     "AgentPayloadPresent = RdpSessionService.FindDeployedAgentExeIn(",
                     "AgentAutoStartReady = RdpSessionService.IsAgentAutoStartReady(",
                     "AgentOnline = RdpSessionService.IsAgentOnline(",
                     "readiness.CredentialSaved = credentialSaved && RdpSessionService.HasCredential(host, targetUser)")
        self.assertNotRegex(probe, r"\b(?:EnsureDirectory|CreateDirectory|WriteKey|DeployAgent|RegisterAgentAutoStartForGate|GetOrCreate)\(")
        for name in ("Task ProbeAndApplyChannelReadinessAsync(", "Task ProbeAndApplyRdpReadinessAsync("):
            actual = block(vm, name)
            self.assertIn("ChannelReadinessProbe.CheckReadiness(host, user, credentialSaved, bridgePath)", actual)
            self.assertNotIn("EnsureDirectory(", actual)
        repair = block(deploy, "string RepairLocal(")
        self.ordered(repair, "if (!gap.IsLocal) continue;", "var target = gap.Channel;",
                     "if (!RdpTargets.IsLocal(RdpTargets.Normalize(target.Host)) || gap.Ready) continue;",
                     "targets.Add(", "DeployAgent(", "RegisterAgentAutoStartForGate(targets)")
        self.assertNotIn("RegisterAgentAutoStartForGate(targets)", probe)

    def test_readiness_is_read_only_and_explicit_repair_stays_local(self):
        gate, probe, deploy = source("AgentStartGate"), source("ChannelReadinessProbe"), source("ChannelAgentDeployment")
        service, vm = source("RdpSessionService"), source("MainViewModel")
        self.assert_readiness_deployment_boundaries(gate, probe, deploy, service, vm)
        mutated = vm.replace("var result = ChannelReadinessProbe.CheckReadiness(",
                             "RdpBridge.For(bridgePath).EnsureDirectory(); var result = ChannelReadinessProbe.CheckReadiness(", 1)
        self.assertNotEqual(mutated, vm)
        with self.assertRaises(AssertionError):
            self.assert_readiness_deployment_boundaries(gate, probe, deploy, service, mutated)
        global_start = vm.index("private async Task ProbeAndApplyRdpReadinessAsync(")
        mutated = vm[:global_start] + vm[global_start:].replace("var result = ChannelReadinessProbe.CheckReadiness(",
            "RdpBridge.For(bridgePath).EnsureDirectory(); var result = ChannelReadinessProbe.CheckReadiness(", 1)
        self.assertNotEqual(mutated, vm)
        with self.assertRaises(AssertionError):
            self.assert_readiness_deployment_boundaries(gate, probe, deploy, service, mutated)
        mutated = deploy.replace("if (!RdpTargets.IsLocal(RdpTargets.Normalize(target.Host)) || gap.Ready) continue;", "", 1)
        self.assertNotEqual(mutated, deploy)
        with self.assertRaises(AssertionError):
            self.assert_readiness_deployment_boundaries(gate, probe, mutated, service, vm)

    def test_install_requires_exit_and_unlocked_slots_before_reuse_or_copy(self):
        service = source("RdpSessionService")
        stop = block(service, "bool TryStopAgentForInstall(")
        self.ordered(stop, "if (!IsDeployedAgentImage(imagePath, slots)) continue;", "process.Kill();",
                     "if (process.WaitForExit(", '"agent-deploy.stop-timeout"', "failures.Add(",
                     "foreach (var slot in slots)", "if (IsPayloadLocked(slot, correlation)) failures.Add(",
                     "return failures.Count == 0;")
        self.ordered(block(service, "bool IsPayloadLocked("), "FileShare.None", "catch (Exception error)", "return true;")
        self.ordered(block(service, "int AutoDeployForInstall("), "if (!TryStopAgentForInstall(",
                     "return AgentAutoDeploy.ExitAgentStopFailed;", "FindCurrentAgentPayload(", "EnsureAgentPayload(")

    def test_mstscax_reuses_a_live_surface_under_the_same_channel_lock_as_removal(self):
        vm = source("MainViewModel")
        guard = "lock (GetChannelMstscaxLock(channelId))"
        start = block(block(vm, "bool StartMstscaxChannel("), guard)
        self.ordered(start, "GetOrCreateMstscaxSurface(channelId,",
                     "Connecting or MstscaxSurfaceState.Connected) return true;", "surface.Configure(", "surface.Connect(")
        remove = block(block(vm, "void DisposeMstscaxSurface("), guard)
        self.assertIn("_channelMstscax.TryRemove(channelId, out surface)", remove)

    def test_online_lookup_and_command_send_require_a_fresh_connection(self):
        manager = session_lifecycle_source()
        for name in ("bool IsOnline(", " TryGetServer("):
            lookup = block(manager, name)
            self.assertIn("_gateways.TryGetValue(key, out var gateway)", lookup)
            self.assertNotRegex(lookup, r"\b(GetOrCreate|CreateGateway|EnsureKey)\(")
        gateway = source("AgentSessionGateway")
        self.assertIn("IsOnline => Volatile.Read(ref _disposed) == 0 && _server.IsOnline;", gateway)
        self.ordered(block(gateway, "bool WriteCommandCore("), "if (!IsOnline)", "return false;",
                     "_server.SendCommand(frame, out error, generation)", "if (sent)", "ResetStatus(command.Id)")
        server = source("AgentSessionServer")
        self.assertIn("return session is not null && session.IsFresh;", block(server, "public bool IsOnline"))
        self.assertIn("IsFresh => !IsRetired && Stopwatch.GetElapsedTime(", server)
        send = block(server, "bool SendCommand(CommandFrame command, out string error")
        stale = ("if (session is null || !session.IsFresh || "
                 "(expectedGeneration != null && session.Generation != expectedGeneration))")
        self.ordered(send, "var session = _session;", stale, "session.Send(command)")
        self.assertIn("return false;", block(send, stale))

    def test_endpoint_identity_includes_normalized_host_across_manager_operations(self):
        manager = session_lifecycle_source()
        declaration = re.search(
            r"internal static string EndpointKey\([^)]*\)\s*=>\s*[^;]+;", manager)
        self.assertIsNotNone(declaration)
        key_declaration = compact(declaration[0])
        self.assertEqual(
            'internal static string EndpointKey(string host, string slug, int port) => '
            '$"{slug}:{port}@{RdpTargets.Normalize(host)}";', key_declaration)
        calls = re.findall(r"\bEndpointKey\(((?:[^()]|\([^()]*\))*)\)", manager)
        self.assertTrue(calls)
        for arguments in calls:
            self.assertEqual(3, len([item for item in arguments.split(",") if item.strip()]),
                             f"EndpointKey must receive host, slug and port: {arguments}")

        endpoint = block(manager, "private static string? TryEndpointKey(")
        self.ordered(endpoint, "channel.AgentPort is < RdpConfig.AgentPortStart or > RdpConfig.AgentPortEnd",
                     "EndpointKey(channel.Host, RdpChannelPaths.Slug(channel.User), channel.AgentPort)")
        create = block(manager, "public AgentSessionGateway? GetOrCreate(")
        self.ordered(create, "EndpointKey(channel.Host, slug, port)",
                     "_gateways.TryGetValue(key, out gateway)", "CreateGateway(channel, slug, port)",
                     "_gateways[key] = gateway", "TrackChannelEndpointLocked(channel, key)")
        for name in (" FindExisting(", " IsOnline(", " IsBusyForDailyPlan(", " TryGetServer("):
            lookup = block(manager, name)
            self.assertIn("TryEndpointKey(channel)", lookup)
            self.assertIn("_gateways.TryGetValue(key, out var gateway)", lookup)
            self.assertNotRegex(lookup, r"\b(GetOrCreate|CreateGateway|EnsureKey)\(")
            self.assertNotRegex(lookup, r"_gateways\s*\[|_gateways\.TryAdd|_channelEndpoints\s*\[")
        refresh = block(manager, " RefreshKey(")
        self.ordered(refresh, "var key = TryEndpointKey(channel);",
                     "channel.IsConfigured && key is not null && !_gateways.ContainsKey(key)")
        track = block(manager, "private GatewayRelease? TrackChannelEndpointLocked(")
        self.ordered(track, "_channelEndpoints.TryGetValue(channel.Id, out var prevKey)",
                     "_channelEndpoints[channel.Id] = newKey;",
                     "_pendingCloseEndpoints.Remove(newKey);",
                     "if (prevKey is null || string.Equals(prevKey, newKey, StringComparison.OrdinalIgnoreCase)) return null;",
                     "return ReleaseEndpointLocked(prevKey);")
        phase = block(manager, " LastPhaseOf(")
        self.ordered(phase, 'var prefix = RdpChannelPaths.Slug(user) + ":";',
                     "foreach (var pair in _gateways)",
                     "!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)",
                     "pair.Value.IsOnline", "return fallback;")

    def assert_shared_endpoint_release_guard(self, manager):
        release = block(manager, "private GatewayRelease? ReleaseEndpointLocked(")
        guard = ("if (string.Equals(mapped, endpointKey, StringComparison.OrdinalIgnoreCase)) "
                 "return null;")
        loop = block(release, "foreach (var mapped in _channelEndpoints.Values)")
        self.assertEqual(guard, compact(loop))
        self.ordered(release,
                     "_pendingCloseEndpoints.Remove(endpointKey);",
                     "foreach (var mapped in _channelEndpoints.Values)",
                     guard,
                     "if (_activeLeaseCounts.TryGetValue(endpointKey, out var activeLeases) && activeLeases > 0)")

    def test_shared_endpoint_reference_keeps_gateway_alive(self):
        manager = session_lifecycle_source()
        guard = ("if (string.Equals(mapped, endpointKey, StringComparison.OrdinalIgnoreCase)) "
                 "return null;")
        self.assert_shared_endpoint_release_guard(manager)

        self.assertEqual(1, manager.count(guard))
        without_guard = manager.replace(guard, "", 1)
        self.assertNotEqual(manager, without_guard)
        with self.subTest(mutation="drop-shared-endpoint-return-null"), \
                self.assertRaises(AssertionError):
            self.assert_shared_endpoint_release_guard(without_guard)

    def assert_try_remove_return_guard(self, manager):
        release = block(manager, "private GatewayRelease? ReleaseEndpointLocked(")
        removal = "if (!_gateways.TryRemove(endpointKey, out var removed))"
        code = compact(release)
        self.assertEqual(1, code.count("_gateways.TryRemove("))
        failed = block(release, removal)
        self.assertEqual("_closingEndpoints.Remove(endpointKey); return null;", compact(failed))
        self.ordered(release,
                     "_closingEndpoints[endpointKey] = fence;",
                     removal,
                     "_closingEndpoints.Remove(endpointKey);",
                     "return null;",
                     "return new GatewayRelease(endpointKey, removed, fence);")

    def test_try_remove_success_is_required_to_return_stale_gateway(self):
        manager = session_lifecycle_source()
        removal = "if (!_gateways.TryRemove(endpointKey, out var removed))"
        self.assert_try_remove_return_guard(manager)

        ignored = manager.replace(
            removal,
            "if (_gateways.TryRemove(endpointKey, out var removed))",
            1,
        )
        self.assertNotEqual(manager, ignored)
        with self.subTest(mutation="ignore-try-remove-success"), \
                self.assertRaises(AssertionError):
            self.assert_try_remove_return_guard(ignored)

    def assert_unbind_contract(self, manager):
        unbind = block(manager, "internal bool UnbindChannel(")
        guard = "if (!_channelEndpoints.Remove(id, out var endpointKey)) return false;"
        self.ordered(unbind,
                     "if (string.IsNullOrWhiteSpace(channelId)) return false;",
                     "var id = channelId.Trim();",
                     "lock (_gate)",
                     "if (!UnbindChannelLocked(id, expectedKey, out released)) return false;")
        helper = block(manager, "private bool UnbindChannelLocked(")
        self.ordered(helper, "released = null;", "if (expectedKey is not null",
                     "!_channelEndpoints.TryGetValue(id, out var current)",
                     "!string.Equals(current, expectedKey, StringComparison.OrdinalIgnoreCase))) return false;",
                     guard, "released = ReleaseEndpointLocked(endpointKey);", "return true;")
        locked = block(unbind, "lock (_gate)")
        self.assertNotIn("CloseReleased(", locked)
        self.assertNotIn("CloseReleased(", helper)
        self.ordered(unbind,
                     "lock (_gate)",
                     "if (!UnbindChannelLocked(id, expectedKey, out released)) return false;",
                     "if (released is not null) CloseReleased(released);",
                     "return true;")

    def test_unbind_only_removes_the_requested_mapping_and_is_idempotent(self):
        manager = session_lifecycle_source()
        self.assert_unbind_contract(manager)
        guard = "if (!_channelEndpoints.Remove(id, out var endpointKey)) return false;"
        mutations = {
            "clear-all-mappings": (
                guard, "_channelEndpoints.Clear(); var endpointKey = string.Empty;"),
            "ignore-missing-or-repeated-channel": (
                guard, "_channelEndpoints.Remove(id, out var endpointKey);"),
            "close-inside-gate": (
                "            if (!UnbindChannelLocked(id, expectedKey, out released)) return false;\n"
                "        }\n"
                "        if (released is not null) CloseReleased(released);",
                "            if (!UnbindChannelLocked(id, expectedKey, out released)) return false;\n"
                "            if (released is not null) CloseReleased(released);\n"
                "        }"),
        }
        for label, (before, after) in mutations.items():
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_unbind_contract(mutated)

    def assert_deferred_lease_release(self, manager):
        acquire = block(manager, "internal AgentSessionLease? TryAcquireLease(")
        locked = block(acquire, "lock (_gate)")
        self.ordered(locked,
                     "if (_disposed || !_channelEndpoints.TryGetValue(id, out var endpointKey) ||",
                     "!_gateways.TryGetValue(endpointKey, out var gateway) ||",
                     "_closingEndpoints.ContainsKey(endpointKey)) return null;",
                     "var lease = new AgentSessionLease(this, ++_nextLeaseId, id, endpointKey, gateway);",
                     "_activeLeases.Add(lease);",
                     "_activeLeaseCounts[endpointKey] = _activeLeaseCounts.TryGetValue(endpointKey, out var count)",
                     "? count + 1",
                     ": 1;",
                     "return lease;")
        release = block(manager, "internal bool ReleaseLease(")
        locked = block(release, "lock (_gate)")
        self.ordered(locked,
                     "if (!_activeLeases.Remove(lease)) return false;",
                     "var endpointKey = lease.EndpointKey;",
                     "if (_activeLeaseCounts.TryGetValue(endpointKey, out var count))",
                     "if (count > 1) _activeLeaseCounts[endpointKey] = count - 1;",
                     "else _activeLeaseCounts.Remove(endpointKey);",
                     "released = ReleaseEndpointLocked(endpointKey, lease.Gateway);")
        self.assertNotIn("CloseReleased(", locked)
        self.assertNotIn("QueueCloseReleased(", locked)
        self.ordered(release,
                     "lock (_gate)",
                     "released = ReleaseEndpointLocked(endpointKey, lease.Gateway);",
                     "if (released is not null) QueueCloseReleased(released);",
                     "return true;")
        endpoint = block(manager, "private GatewayRelease? ReleaseEndpointLocked(")
        self.ordered(endpoint,
                     "foreach (var mapped in _channelEndpoints.Values)",
                     "if (string.Equals(mapped, endpointKey, StringComparison.OrdinalIgnoreCase)) return null;",
                     "if (_activeLeaseCounts.TryGetValue(endpointKey, out var activeLeases) && activeLeases > 0)",
                     "if (_gateways.ContainsKey(endpointKey)) _pendingCloseEndpoints.Add(endpointKey);",
                     "return null;",
                     "if (!_gateways.TryGetValue(endpointKey, out var gateway) ||",
                     "var fence = new EndpointCloseFence(gateway.Port);",
                     "_closingEndpoints[endpointKey] = fence;",
                     "if (!_gateways.TryRemove(endpointKey, out var removed))",
                     "return new GatewayRelease(endpointKey, removed, fence);")
        self.assertLess(endpoint.index("activeLeases > 0"), endpoint.index("_gateways.TryRemove("))

    def test_last_lease_release_defers_close_until_all_leases_and_mappings_are_gone(self):
        manager = session_lifecycle_source()
        self.assert_deferred_lease_release(manager)
        for name in ("internal AgentSessionLease? TryAcquireLease(",
                     "internal bool ReleaseLease(", "internal bool UnbindChannel(",
                     "private GatewayRelease? ReleaseEndpointLocked(",
                     "private GatewayRelease? TrackChannelEndpointLocked("):
            self.assertNotRegex(block(manager, name), r"LastStatusPhase|IsBusyForDailyPlan")
        mutations = {
            "lease-count-not-incremented": (
                "? count + 1", "? count"),
            "active-leases-never-defer-close": (
                "activeLeases > 0", "activeLeases < 0"),
            "close-inside-gate": (
                "            released = ReleaseEndpointLocked(endpointKey, lease.Gateway);\n"
                "        }\n"
                "        if (released is not null) QueueCloseReleased(released);",
                "            released = ReleaseEndpointLocked(endpointKey, lease.Gateway);\n"
                "            if (released is not null) QueueCloseReleased(released);\n"
                "        }"),
        }
        for label, (before, after) in mutations.items():
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_deferred_lease_release(mutated)

    def assert_lease_token_contract(self, manager):
        self.assertIn(
            "internal bool Release() => Interlocked.Exchange(ref _owner, null)?.ReleaseLease(this) ?? false;",
            manager)
        self.assertIn("public void Dispose() => Release();", manager)
        release = block(manager, "internal bool ReleaseLease(")
        self.assertIn("if (!_activeLeases.Remove(lease)) return false;",
                      compact(block(release, "lock (_gate)")))

    def test_lease_tokens_and_release_are_idempotent(self):
        manager = session_lifecycle_source()
        self.assert_lease_token_contract(manager)
        mutations = {
            "non-atomic-token-release": (
                "Interlocked.Exchange(ref _owner, null)", "_owner"),
            "duplicate-release-not-consumed": (
                "if (!_activeLeases.Remove(lease)) return false;",
                "if (!_activeLeases.Contains(lease)) return false;"),
        }
        for label, (before, after) in mutations.items():
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_lease_token_contract(mutated)

    def assert_close_fence_contract(self, manager):
        fence = block(manager, "private sealed class EndpointCloseFence")
        begin = block(fence, "internal void BeginClose(")
        self.assertIn("_closingThreadId = Environment.CurrentManagedThreadId;", begin)
        wait = block(fence, "internal WaitResult Wait(int millisecondsTimeout)")
        self.ordered(wait,
                     "if (_cancelled) return WaitResult.Cancelled;",
                     "if (_completed) return WaitResult.Completed;",
                     "if (_closingThreadId == Environment.CurrentManagedThreadId) return WaitResult.Reentrant;",
                     "Monitor.Wait(_gate, millisecondsTimeout);",
                     "return _closingThreadId == Environment.CurrentManagedThreadId",
                     "? WaitResult.Reentrant",
                     ": WaitResult.Pending;")
        completion = block(fence, "internal WaitResult WaitForCompletion(")
        self.ordered(completion,
                     "if (_completed) return WaitResult.Completed;",
                     "if (_closingThreadId == Environment.CurrentManagedThreadId) return WaitResult.Reentrant;",
                     "Monitor.Wait(_gate, millisecondsTimeout);",
                     "return _closingThreadId == Environment.CurrentManagedThreadId",
                     "? WaitResult.Reentrant",
                     ": WaitResult.Pending;")
        self.ordered(block(fence, "internal void CancelWaiters("),
                     "_cancelled = true;", "Monitor.PulseAll(_gate);")
        self.ordered(block(fence, "internal void Complete("),
                     "_completed = true;", "Monitor.PulseAll(_gate);")
        self.assertNotIn("Monitor.Wait(_gate);", manager)
        endpoint = block(manager, "private GatewayRelease? ReleaseEndpointLocked(")
        self.ordered(endpoint,
                     "var fence = new EndpointCloseFence(gateway.Port);",
                     "_closingEndpoints[endpointKey] = fence;",
                     "if (!_gateways.TryRemove(endpointKey, out var removed))")
        close = block(manager, "private void CloseReleased(")
        self.assertLess(close.index("ChannelSessionRelease.Close(release.Gateway)"),
                        close.index("release.Fence.Complete();"))
        self.ordered(close,
                     "release.Fence.BeginClose();",
                     "try { ChannelSessionRelease.Close(release.Gateway); }",
                     "finally",
                     "lock (_gate)",
                     "_closingEndpoints.Remove(release.EndpointKey);",
                     "release.Fence.Complete();")
        self.assertNotIn("ChannelSessionRelease.Close(release.Gateway)", block(close, "lock (_gate)"))
        create = block(manager, "public AgentSessionGateway? GetOrCreate(")
        loop = block(create, "while (true)")
        locked = block(loop, "lock (_gate)")
        self.assertIn("closing = FindClosingEndpointLocked(key, port); if (closing is null)", compact(locked))
        self.assertNotIn("closing.Wait", locked)
        after = after_block(loop, "lock (_gate)")
        self.assertIn("closing.Wait(250)", after)
        self.ordered(after, "closing.Wait(250)",
                     "EndpointCloseFence.WaitResult.Cancelled or EndpointCloseFence.WaitResult.Reentrant",
                     "return null;")

    def test_close_fence_blocks_rebind_until_listener_and_gateway_close_finish(self):
        manager = session_lifecycle_source()
        self.assert_close_fence_contract(manager)
        mutations = {
            "remove-fence-before-try-remove": (
                "        var fence = new EndpointCloseFence(gateway.Port);\n"
                "        _closingEndpoints[endpointKey] = fence;\n"
                "        if (!_gateways.TryRemove(endpointKey, out var removed))",
                "        var fence = new EndpointCloseFence(gateway.Port);\n"
                "        if (!_gateways.TryRemove(endpointKey, out var removed))"),
            "complete-fence-before-close": (
                "        try { ChannelSessionRelease.Close(release.Gateway); }\n        finally",
                "        release.Fence.Complete();\n"
                "        try { ChannelSessionRelease.Close(release.Gateway); }\n        finally"),
            "do-not-wait-for-close-before-recreate": (
                "            var wait = closing.Wait(250);\n", ""),
            "ignore-cancelled-or-reentrant-waiter": (
                "            if (wait is EndpointCloseFence.WaitResult.Cancelled or "
                "EndpointCloseFence.WaitResult.Reentrant)\n"
                "                return null;\n", ""),
            "do-not-pulse-waiters-on-cancel": (
                "        internal void CancelWaiters()\n"
                "        {\n"
                "            lock (_gate)\n"
                "            {\n"
                "                _cancelled = true;\n"
                "                Monitor.PulseAll(_gate);\n"
                "            }\n"
                "        }",
                "        internal void CancelWaiters()\n"
                "        {\n"
                "            lock (_gate)\n"
                "            {\n"
                "                _cancelled = true;\n"
                "            }\n"
                "        }"),
            "untimed-fence-wait": (
                "Monitor.Wait(_gate, millisecondsTimeout);", "Monitor.Wait(_gate);"),
        }
        for label, (before, after) in mutations.items():
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_close_fence_contract(mutated)

    def assert_rebind_contract(self, manager):
        track = block(manager, "private GatewayRelease? TrackChannelEndpointLocked(")
        self.ordered(track,
                     "_channelEndpoints.TryGetValue(channel.Id, out var prevKey)",
                     "_channelEndpoints[channel.Id] = newKey;",
                     "_pendingCloseEndpoints.Remove(newKey);",
                     "if (prevKey is null || string.Equals(prevKey, newKey, StringComparison.OrdinalIgnoreCase)) return null;",
                     "return ReleaseEndpointLocked(prevKey);")
        create = block(manager, "public AgentSessionGateway? GetOrCreate(")
        locked = block(create, "lock (_gate)")
        self.ordered(locked,
                     "if (!_gateways.TryGetValue(key, out gateway))",
                     "_gateways[key] = gateway;",
                     "stale = TrackChannelEndpointLocked(channel, key);")

    def test_rebind_after_pending_close_cancels_close_without_dropping_live_gateway(self):
        manager = session_lifecycle_source()
        self.assert_rebind_contract(manager)
        mutated = manager.replace("_pendingCloseEndpoints.Remove(newKey);\n", "", 1)
        self.assertNotEqual(manager, mutated)
        with self.subTest(mutation="rebind-keeps-pending-close"), \
                self.assertRaises(AssertionError):
            self.assert_rebind_contract(mutated)

    def assert_dispose_contract(self, manager):
        dispose = block(manager, "public void Dispose()\n")
        locked = block(dispose, "lock (_gate)")
        self.ordered(locked,
                     "if (_disposed) return;",
                     "_disposed = true;",
                     "gateways = new List<AgentSessionGateway>(_gateways.Values);",
                     "closing = new List<EndpointCloseFence>(_closingEndpoints.Values);",
                     "_gateways.Clear();",
                     "_channelEndpoints.Clear();",
                     "_activeLeases.Clear();",
                     "_activeLeaseCounts.Clear();",
                     "_pendingCloseEndpoints.Clear();")
        self.assertNotIn("_closingEndpoints.Clear();", locked)
        self.assertNotIn("_closingEndpoints.Clear();", dispose)
        self.assertNotRegex(locked, r"\b(?:Close|CloseListener|CloseReleased|CloseFailedStart|CancelWaiters|WaitForCompletion)\(")
        self.ordered(dispose,
                     "lock (_gate)",
                     "foreach (var fence in closing) fence.CancelWaiters();",
                     "foreach (var gateway in gateways) ChannelSessionRelease.Close(gateway);",
                     "foreach (var fence in closing)",
                     "while (fence.WaitForCompletion(250) == EndpointCloseFence.WaitResult.Pending)")

    def test_dispose_drains_inflight_closes_outside_the_same_gate(self):
        manager = session_lifecycle_source()
        self.assert_dispose_contract(manager)
        mutations = {
            "retain-leased-endpoints": (
                "            _activeLeases.Clear();\n"
                "            _activeLeaseCounts.Clear();\n"
                "            _pendingCloseEndpoints.Clear();\n",
                ""),
            "close-inside-dispose-gate": (
                "        }\n"
                "        foreach (var fence in closing) fence.CancelWaiters();",
                "            foreach (var gateway in gateways) ChannelSessionRelease.Close(gateway);\n"
                "        }\n"
                "        foreach (var fence in closing) fence.CancelWaiters();"),
            "clear-closing-before-completion": (
                "            closing = new List<EndpointCloseFence>(_closingEndpoints.Values);\n",
                "            closing = new List<EndpointCloseFence>(_closingEndpoints.Values);\n"
                "            _closingEndpoints.Clear();\n"),
            "forget-inflight-closes": (
                "            closing = new List<EndpointCloseFence>(_closingEndpoints.Values);\n",
                "            closing = new List<EndpointCloseFence>();\n"),
            "do-not-wait-for-inflight-close": (
                "        foreach (var fence in closing)\n"
                "        {\n"
                "            while (fence.WaitForCompletion(250) == EndpointCloseFence.WaitResult.Pending)\n"
                "            {\n"
                "            }\n"
                "        }\n",
                ""),
            "do-not-cancel-disposed-waiters": (
                "        foreach (var fence in closing) fence.CancelWaiters();\n",
                ""),
        }
        for label, (before, after) in mutations.items():
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_dispose_contract(mutated)

    def assert_creation_cleanup_contract(self, manager):
        creation = block(manager, "internal static GatewayCreation CreateGateway(")
        failure = block(creation, "catch (Exception ex)")
        self.assertNotRegex(failure, r"\b(?:Close|CloseListener|CloseFailedStart)\(")
        self.assertIn("bool started = false", manager)
        self.assertIn("Started = started;", manager)
        self.assertEqual(creation.count("started: true"), 1)
        self.assertIn("server.Start(); return new GatewayCreation(gateway, server, started: true);", compact(creation))
        self.assertIn("return new GatewayCreation(gateway, server);", failure)
        get = block(manager, "public AgentSessionGateway? GetOrCreate(")
        loop = block(get, "while (true)")
        locked = block(loop, "lock (_gate)")
        self.assertNotRegex(
            locked,
            r"\b(?:Close|CloseListener|CloseReleased|CloseFailedStart|CloseFailedStartResources)\(")
        self.assertIn("if (_disposed || !creation.Started || created is null)", locked)
        self.assertIn("_closingEndpoints[key] = fence;", locked)
        self.assertIn("failed = new GatewayStartFailure(key, creation, fence);", locked)
        self.assertNotIn("CloseFailedStart", loop)
        tail = after_block(get, "while (true)")
        self.ordered(tail, "if (failed is not null)", "CloseFailedStart(failed);", "return null;")
        close_failed = block(manager, "private void CloseFailedStart(")
        self.ordered(close_failed,
                     "failure.Fence.BeginClose();",
                     "try { CloseFailedStartResources(failure.Creation); }",
                     "finally",
                     "lock (_gate)",
                     "_closingEndpoints.Remove(failure.EndpointKey);",
                     "failure.Fence.Complete();")
        self.assertNotIn("CloseFailedStartResources", block(close_failed, "lock (_gate)"))
        resources = block(manager, "private static void CloseFailedStartResources(")
        self.ordered(resources,
                     "var gateway = creation.Gateway;",
                     "if (gateway is not null) ChannelSessionRelease.Close(gateway);",
                     "var server = creation.Server;",
                     "if (server is not null) ChannelSessionRelease.CloseListener(server);")

    def test_create_gateway_failure_is_closed_outside_lock_after_listener(self):
        manager = session_lifecycle_source()
        self.assert_creation_cleanup_contract(manager)
        self.ordered(block(source("ChannelSessionRelease"), "void Close("), "CloseListener(gateway.Server);",
                     "try { gateway.Dispose(); }")
        mutations = {
            "publish-listener-on-start-throw": ("if (_disposed || !creation.Started || created is null)", "if (created is null)"),
            "mark-failed-gateway-started": (
                "return new GatewayCreation(gateway, server);", "return new GatewayCreation(gateway, server, started: true);"),
            "drop-before-start": ("server.Start();", ""),
            "close-inside-create-catch": (
                "            FailureLog.Write(stage, ex, channel.Id, port);\n",
                "            FailureLog.Write(stage, ex, channel.Id, port);\n"
                "            if (gateway is not null) ChannelSessionRelease.Close(gateway);\n"),
            "cleanup-inside-manager-gate": (
                "                        var created = creation.Gateway;\n"
                "                        if (_disposed || !creation.Started || created is null)\n"
                "                        {\n"
                "                            if (creation.Server is not null)\n"
                "                            {\n"
                "                                var fence = new EndpointCloseFence(port);\n"
                "                                _closingEndpoints[key] = fence;\n"
                "                                failed = new GatewayStartFailure(key, creation, fence);\n"
                "                            }\n"
                "                            break;\n"
                "                        }\n",
                "                        var created = creation.Gateway;\n"
                "                        if (_disposed || !creation.Started || created is null)\n"
                "                        {\n"
                "                            if (creation.Server is not null)\n"
                "                            {\n"
                "                                var fence = new EndpointCloseFence(port);\n"
                "                                _closingEndpoints[key] = fence;\n"
                "                                failed = new GatewayStartFailure(key, creation, fence);\n"
                "                            }\n"
                "                            CloseFailedStartResources(creation);\n"
                "                            break;\n"
                "                        }\n"),
            "drop-listener-before-gateway-fallback": (
                "            var server = creation.Server;\n"
                "            if (server is not null) ChannelSessionRelease.CloseListener(server);\n",
                ""),
            "drop-gateway-cleanup": (
                "        if (gateway is not null) ChannelSessionRelease.Close(gateway);\n"
                "        else\n"
                "        {\n"
                "            var server = creation.Server;\n"
                "            if (server is not null) ChannelSessionRelease.CloseListener(server);\n"
                "        }\n",
                "        _ = gateway;\n"),
            "forget-failed-start-fence": (
                "                                _closingEndpoints[key] = fence;\n",
                ""),
        }
        for label, (before, after) in mutations.items():
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_creation_cleanup_contract(mutated)

    def test_remove_channel_only_commits_after_a_current_choice(self):
        vm = source("MainViewModel")
        body = block(vm, "Task RemoveChannelAsync(")
        before_prompt, prompt, _ = body.partition("await PromptReassignAsync(")
        self.assertTrue(prompt)
        self.assertNotRegex(before_prompt, r"\.ChannelId\s*=|SaveConfig\(|DisposeMstscaxSurface\(")
        self.ordered(body, "PrepareChannelRemoval(channel)", "await PromptReassignAsync(plan.Prompt)",
                     "if (target is null) return;", "CommitChannelRemoval(channel, plan, target")
        release = source('MainViewModel.ChannelRemoval')
        self.ordered(block(release, "bool CommitChannelRemoval("), "if (ChannelRemovalBusy) return false;",
                     "CaptureRemovedChannelResources(channel.Id)", "ConfigSaveCoordinator.SaveNow(",
                     "ChannelRemovalFiles.Commit(", "Config.Rdp.Channels.Remove(channel)", "release();", "ReloadChannels(")
        plan = (APP / 'Application/Editing/ChannelRemovalPlan.cs').read_text(encoding='utf-8-sig')
        self.ordered(plan, "if (target is null || currentRevision != Before.Revision || !_source.Matches(channels)) return false;",
                     "if (target == TaskScopePlanner.KeepOrphan)", "!destination.Matches(channels)", "var next = Before.Copy();",
                     "rows.Count != 1 || item.Slot.Queues.Any(q => Same(q.ChannelId, target))", "rows[0].ChannelId = target;",
                     "next.Bindings.RemoveAll(")
        self.ordered(release, 'if (Reused())', 'current.Equals(client)', '_channelMstsc.Remove(id)',
                     'ReferenceEquals(embedded, GetSurfaceClient(id))', 'DisposeSurface(id)', 'lock (GetChannelMstscaxLock(id))',
                     'ReferenceEquals(target, now)', 'ReferenceEquals(capture, bound)', '_channelMstscax.TryRemove(',
                     'DisposeCaptureSession(id, capture)', 'surface.Dispose()')
        dialog = block(vm, "Task<string?> PromptReassignAsync(")
        self.assertIn("box.SelectedIndex = 0;", dialog)
        self.assertIn("TaskScopePlanner.KeepOrphan", plan)

    def test_channel_removal_behavior_checks_are_linked(self):
        runner = APP.parents[1] / "tests" / "RunnerMemoryChecks"
        project = (runner / "RunnerMemoryChecks.csproj").read_text(encoding="utf-8-sig").replace("\\", "/")
        self.assertIn('Include="ChannelRemovalChecks.cs"', project)
        self.assertIn("Application/Editing/ChannelRemovalPlan.cs", project)
        self.assertIn("ChannelRemovalChecks.Run", (runner / "Program.cs").read_text(encoding="utf-8-sig"))

    def test_reload_retires_only_bindings_that_no_longer_match(self):
        manager = session_lifecycle_source()
        vm = source("MainViewModel")
        self.assertNotIn("ReconcileBindings(", block(vm, "void ReloadChannels("))
        self.ordered(block(source("MainViewModel.ChannelRemoval"), "bool CommitChannelRemoval("), "ChannelRemovalFiles.Commit(", "Config.Rdp.Channels.Remove(channel)", "release();", "ReloadChannels(")
        self.ordered(block(vm, "Task ImportConfigAsync("), "ReloadChannels(refreshReadiness: false);",
                     "saved = ConfigSaveCoordinator.SaveNow(", "if (!saved) throw new IOException(")
        reconcile = block(manager, "void ReconcileBindings(")
        self.ordered(reconcile, "TryEndpointKey(channel)", "Include(settingsChannel);", "foreach (var candidate in configured)",
                     "lock (_gate)", "if (_disposed) return;",
                     "foreach (var binding in new List<KeyValuePair<string, string>>(_channelEndpoints))",
                     "!string.Equals(expected, binding.Value, StringComparison.OrdinalIgnoreCase)",
                     "UnbindChannelLocked(binding.Key, binding.Value, out var released) && released is not null",
                     "releases.Add(released);", "foreach (var release in releases) QueueCloseReleased(release);")
        self.assertNotRegex(reconcile, r"\b(GetOrCreate|CreateGateway|RefreshKey|EnsureKey|StartListeners|CloseReleased)\(")
        self.assertNotIn("QueueCloseReleased(", block(reconcile, "lock (_gate)"))
        self.assert_unbind_contract(manager)

    def assert_saved_endpoint_close_contract(self, manager, vm):
        save = block(vm, "IConfigSaveHost.SaveConfigNow(")
        reconcile = "_agentSessions.ReconcileBindings(Config.Rdp.Channels, ChannelFromSettings());"
        self.ordered(save, "ConfigFileCommit.Write(", "catch (Exception error)", "return false;", reconcile,
                     'FailureLog.Write("config.reconcile-agent-endpoints", error, id);', "return true;")
        self.assertNotIn("ReconcileBindings", block(save, "catch (Exception error)"))
        self.assertEqual(save.count(reconcile), 1)
        self.assertEqual(vm.count(reconcile), 1)
        self.assertNotIn("ReconcileBindings(", block(vm, "void ReloadChannels("))
        reload = block(manager, "void ReconcileBindings(")
        self.assertNotIn("QueueCloseReleased(", block(reload, "lock (_gate)"))
        self.assertIn("foreach (var release in releases) QueueCloseReleased(release);",
                      after_block(reload, "lock (_gate)"))
        work = block(manager, "private void QueueCloseReleased(")
        self.ordered(work, "try { CloseReleased(release); }",
                     "ThreadPool.QueueUserWorkItem(_ => FinishClose())", "return;",
                     "FinishClose();")
        self.assertNotIn("WaitForCompletion(", work)

    def test_saved_endpoint_cleanup_is_passive_and_fenced_off_ui(self):
        manager, vm = session_lifecycle_source(), source("MainViewModel")
        self.assert_saved_endpoint_close_contract(manager, vm)
        for label, before, after in (
            ("sync-close", "foreach (var release in releases) QueueCloseReleased(release);",
             "foreach (var release in releases) CloseReleased(release);"),
            ("queue-under-manager-gate", "                    releases.Add(released);",
             "                    QueueCloseReleased(released);"),
            ("no-queued-worker", "if (ThreadPool.QueueUserWorkItem(_ => FinishClose())) return;",
             "FinishClose();"),
        ):
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_saved_endpoint_close_contract(mutated, vm)
        early = vm.replace("try { _agentSessions.ReconcileBindings(Config.Rdp.Channels, ChannelFromSettings()); }", "", 1)
        early = early.replace("ordersChanged = ConfigFileCommit.Write(",
                              "_agentSessions.ReconcileBindings(Config.Rdp.Channels, ChannelFromSettings()); ordersChanged = ConfigFileCommit.Write(", 1)
        with self.assertRaises(AssertionError):
            self.assert_saved_endpoint_close_contract(manager, early)

    def assert_port_ownership_close_contract(self, manager, vm):
        get = block(manager, "public AgentSessionGateway? GetOrCreate(")
        locked = block(block(get, "while (true)"), "lock (_gate)")
        self.ordered(locked, "closing = FindClosingEndpointLocked(key, port);", "if (closing is null)",
                     "if (!_gateways.TryGetValue(key, out gateway))", "if (HasPortOwnerLocked(port))",
                     "portBusy = true;", "break;", "CreateGateway(channel, slug, port)",
                     "new EndpointCloseFence(port)", "_gateways[key] = gateway;")
        self.ordered(after_block(block(get, "while (true)"), "lock (_gate)"),
                     "if (!waitForClose)", 'FailureLog.Write("agent-manager.endpoint-close-pending"',
                     "return null;", "closing.Wait(250)")
        self.ordered(after_block(get, "while (true)"), "if (portBusy)", "return null;")
        find = block(manager, "private EndpointCloseFence? FindClosingEndpointLocked(")
        self.ordered(find, "_closingEndpoints.TryGetValue(endpointKey, out var exact)", "return exact;",
                     "foreach (var fence in _closingEndpoints.Values)", "if (fence.Port == port) return fence;",
                     "return null;")
        owner = block(manager, "private bool HasPortOwnerLocked(")
        self.ordered(owner, "foreach (var gateway in _gateways.Values)", "if (gateway.Port == port) return true;",
                     "return false;")
        self.assertIn("new EndpointCloseFence(gateway.Port)", block(manager, "private GatewayRelease? ReleaseEndpointLocked("))
        self.assertIn("EndpointCloseFence(int port) => Port = port;", manager)
        self.assertEqual(vm.count("_agentSessions.GetOrCreate("), 3)
        self.assertEqual(vm.count("waitForClose: !_dispatcher.HasThreadAccess"), 2)
        connect = block(vm, "private bool TryConnectChannelFromMcp(")
        self.ordered(connect, "_agentSessions.GetOrCreate(channel, waitForClose: false);",
                     "if (UsesMstscaxMode)", "if (IsEmbeddedMode)", "ConnectSurfaceNow(channel)")
        self.assertIn("if (startListener) GetOrCreate(channel, waitForClose: false);", manager)
        self.assertNotIn("CloseReleased(stale);", get.replace("QueueCloseReleased(stale);", ""))
        self.assertIn("if (stale is not null) { QueueCloseReleased(stale);", compact(get))

    def test_port_fence_blocks_new_identity_until_old_listener_released(self):
        manager, vm = session_lifecycle_source(), source("MainViewModel")
        self.assert_port_ownership_close_contract(manager, vm)
        for label, before, after in (
            ("ignore-alias", "if (fence.Port == port) return fence;", "if (false) return fence;"),
            ("ignore-live-owner", "if (HasPortOwnerLocked(port))", "if (false)"),
            ("ui-wait-unconditionally", "if (!waitForClose)", "if (false)"),
            ("lost-port", "new EndpointCloseFence(gateway.Port)", "new EndpointCloseFence(0)"),
        ):
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_port_ownership_close_contract(mutated, vm)

    def assert_shared_slug_key_write_contract(self, manager):
        prepare = block(manager, "internal static GatewayCreation CreateGateway(")
        self.ordered(prepare, 'Path.Combine(bridgeDir, "agent.key")',
                     "if (!EnsureKey(channel, slug, keyPath, password, out _, out var error))",
                     "return new GatewayCreation(null, null);", "server.Start();")
        get = block(block(block(manager, "public AgentSessionGateway? GetOrCreate("),
                          "while (true)"), "lock (_gate)")
        self.assertIn("var creation = CreateGateway(channel, slug, port);", get)
        refresh = block(block(manager, "public bool RefreshKey("), "lock (_gate)")
        self.ordered(refresh, 'Path.Combine(RdpChannelPaths.AgentBridgeDir(slug), "agent.key")',
                     "if (!EnsureKey(channel, slug, keyPath, password, out changed, out var error))",
                     "return false;", "var key = TryEndpointKey(channel);")
        write = block(manager, "private bool EnsureKey(")
        self.ordered(write, "AgentKeyStore.DeriveKey(password, slug)",
                     "AgentKeyStore.ReadKey(path, channel.Id)", "if (!changed) return true;",
                     "if (KeyResourceHasOtherOwnerLocked(TryEndpointKey(channel), slug))",
                     "return false;", "return AgentKeyStore.WriteKey(")
        self.assertEqual(manager.count("AgentKeyStore.WriteKey("), 1)
        owners = block(manager, "private bool KeyResourceHasOtherOwnerLocked(")
        self.ordered(owners, 'var prefix = slug + ":";', "foreach (var existing in _gateways.Keys)",
                     "existing.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)",
                     "!string.Equals(existing, endpointKey, StringComparison.OrdinalIgnoreCase)) return true;",
                     "foreach (var closing in _closingEndpoints.Keys)",
                     "closing.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;",
                     "return false;")

    def test_shared_key_is_not_overwritten_during_owned_or_closing_endpoint(self):
        manager = session_lifecycle_source()
        self.assert_shared_slug_key_write_contract(manager)
        for label, before, after in (
            ("bypass-owner", "if (KeyResourceHasOtherOwnerLocked(TryEndpointKey(channel), slug))", "if (false)"),
            ("permit-other-host", "!string.Equals(existing, endpointKey, StringComparison.OrdinalIgnoreCase)) return true;",
             "false) return true;"),
            ("ignore-closing-slug", "if (closing.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;",
             "if (false) return true;"),
            ("rewrite-matching-key", "if (!changed) return true;", ""),
        ):
            mutated = manager.replace(before, after, 1)
            self.assertNotEqual(manager, mutated)
            with self.subTest(mutation=label), self.assertRaises(AssertionError):
                self.assert_shared_slug_key_write_contract(mutated)
        # Model the key-ownership rule independently of Windows credentials, IO and listener creation.
        def can_write(endpoint, slug, gateways, closing, changed):
            prefix = slug.casefold() + ":"
            different = any(e.casefold().startswith(prefix) and e.casefold() != endpoint.casefold()
                            for e in gateways)
            still_closing = any(e.casefold().startswith(prefix) for e in closing)
            return not changed or not (different or still_closing)

        endpoint = "game:40960@local"
        other = "game:40961@remote"
        self.assertTrue(can_write(endpoint, "game", [endpoint], [], True))
        self.assertFalse(can_write(endpoint, "game", [other], [], True))
        self.assertFalse(can_write(endpoint, "game", [], [endpoint], True))
        self.assertFalse(can_write(endpoint, "game", [], [other], True))
        self.assertTrue(can_write(endpoint, "game", [other], [other], False))
        self.assertTrue(can_write(endpoint, "game", ["games:40960@local"], [], True))
        self.assertTrue(can_write(endpoint, "game", [], [], True))

    def test_run_pins_exact_gateway_until_accepted_terminal_transition(self):
        session = source("RdpChannelSession")
        manager = session_lifecycle_source()
        vm = source("MainViewModel")
        acquire = block(manager, "internal AgentSessionLease? TryAcquireLease(")
        self.ordered(acquire, "TryEndpointKey(channel)", "lock (_gate)",
                     "_channelEndpoints.TryGetValue(id, out var endpointKey)",
                     "!string.Equals(endpointKey, expectedKey, StringComparison.OrdinalIgnoreCase)",
                     "!ReferenceEquals(gateway, expectedGateway)) return null;", "_activeLeases.Add(lease);")
        dispatch = block(vm, "Task RunChannelAsync(")
        invalid = "if (session.Gateway is not AgentSessionGateway agentGateway || session.Channel is not { } owner)"
        self.ordered(dispatch, invalid, "await FinishStartupOnUiAsync(", "return;",
                     "TryAcquireLease(owner, agentGateway);", "if (lease is null)", "await FinishStartupOnUiAsync(",
                     "return;", "if (!session.TryAttachEndpointLease(lease))", "lease.Dispose();", "return;",
                     "await RunChannelCoreAsync(")
        self.assertIn("return;", block(dispatch, invalid))
        pin = block(block(session, "bool TryAttachEndpointLease("), "lock (_endpointLeaseGate)")
        self.ordered(pin, "if (_endpointLeaseEnded || _endpointLease is not null) return false;", "_endpointLease = lease;", "return true;")
        drop = block(session, "void ReleaseEndpointLease(")
        self.ordered(drop, "lock (_endpointLeaseGate)", "_endpointLeaseEnded = true;", "lease = _endpointLease;",
                     "_endpointLease = null;", "lease?.Dispose();")
        self.assertNotIn("Dispose", block(drop, "lock (_endpointLeaseGate)"))
        owner = (APP / 'Application/Runs/RunSessionOwner.cs').read_text(encoding='utf-8-sig')
        self.assertIn('Runs.Complete(session, result, correlation, publish)', vm)
        self.ordered(block(owner, 'void Complete('), 'RunLifecycle.CompletePart(', '() => effects.EndStall(session),')
        self.assertIn('=> EndStallPreview(session);', (APP / 'ViewModels/MainViewModel.RunEffects.cs').read_text(encoding='utf-8-sig'))
        lifecycle = (APP / 'Application/Runs/RunLifecycle.cs').read_text(encoding='utf-8-sig')
        self.ordered(block(lifecycle, 'bool CompletePart('), 'batch.TryCompleteAndRetire(session, result,',
                     'endStall, session.ReleaseEndpointLease)) return false;', 'PublishAccepted(')
        self.ordered(block(source("RunBatch"), "bool TryCompleteAndRetire("),
                     "if (!TryComplete(session, result)) return false;", "try", 'RetireStep("run.release-stall-preview", endStall);',
                     'finally { RetireStep("run.release-endpoint-lease", releaseEndpointLease); }', "return true;")
        self.assertNotIn("ReleaseEndpointLease(", block(vm, "Task RunChannelAsync("))

    def test_failed_creation_cleanup_does_not_hold_manager_lock(self):
        manager = session_lifecycle_source()
        self.assert_creation_cleanup_contract(manager)
        manager_lock = threading.Lock()
        cleanup_started = threading.Event()
        release_cleanup = threading.Event()
        cleaned = []

        def create_failure():
            with manager_lock:
                pending = ("listener", "gateway")
            cleanup_started.set()
            if release_cleanup.wait(2):
                cleaned.append(pending)

        worker = threading.Thread(target=create_failure, daemon=True)
        worker.start()
        try:
            self.assertTrue(cleanup_started.wait(2))
            acquired = manager_lock.acquire(timeout=1)
            self.assertTrue(acquired, "failed-start cleanup must not hold the manager gate")
            if acquired:
                manager_lock.release()
            release_cleanup.set()
            worker.join(2)
            self.assertFalse(worker.is_alive())
            self.assertEqual([("listener", "gateway")], cleaned)
        finally:
            release_cleanup.set()
            worker.join(2)

    def test_dispose_waits_for_inflight_close_and_wakes_rebind_waiter(self):
        manager = session_lifecycle_source()
        self.assert_close_fence_contract(manager)
        self.assert_dispose_contract(manager)
        fence = CloseFenceMemory()
        close_started = threading.Event()
        release_close = threading.Event()
        close_done = threading.Event()
        dispose_done = threading.Event()
        waiter_result = []
        waiter_done = threading.Event()

        def close_inflight():
            fence.begin_close()
            close_started.set()
            release_close.wait()
            fence.complete()
            close_done.set()

        def wait_for_rebind():
            while True:
                result = fence.wait(0.05)
                if result != "pending":
                    waiter_result.append(result)
                    break
            waiter_done.set()

        def dispose():
            fence.cancel_waiters()
            while not fence.wait_for_completion(0.25):
                pass
            dispose_done.set()

        close_thread = threading.Thread(target=close_inflight, daemon=True)
        waiter_thread = threading.Thread(target=wait_for_rebind, daemon=True)
        dispose_thread = threading.Thread(target=dispose, daemon=True)
        try:
            close_thread.start()
            self.assertTrue(close_started.wait(2))
            waiter_thread.start()
            self.assertTrue(fence.rebind_waited.wait(2))
            dispose_thread.start()
            self.assertTrue(fence.completion_waited.wait(2))
            self.assertTrue(waiter_done.wait(2))
            self.assertEqual(["cancelled"], waiter_result)
            self.assertFalse(dispose_done.is_set())
            release_close.set()
            self.assertTrue(close_done.wait(2))
            self.assertTrue(dispose_done.wait(2))
        finally:
            release_close.set()
            for thread in (close_thread, waiter_thread, dispose_thread):
                if thread.ident is not None:
                    thread.join(2)
                    self.assertFalse(thread.is_alive())

    def test_close_fence_reentry_does_not_wait_for_itself(self):
        fence = CloseFenceMemory()
        fence.begin_close()
        self.assertEqual("reentrant", fence.wait(0.05))
        self.assertTrue(fence.wait_for_completion(0.05))
        fence.cancel_waiters()
        self.assertEqual("cancelled", fence.wait(0.05))
        fence.complete()
        self.assertTrue(fence.wait_for_completion(0.05))

    def test_endpoint_key_format_is_injective_and_preserves_slug_prefix(self):
        manager = session_lifecycle_source()
        declaration = re.search(
            r"internal static string EndpointKey\([^)]*\)\s*=>\s*[^;]+;", manager)
        self.assertIsNotNone(declaration)
        key_declaration = compact(declaration[0])
        self.assertIn('$"{slug}:{port}@{RdpTargets.Normalize(host)}"', key_declaration)
        endpoint = block(manager, "private static string? TryEndpointKey(")
        self.assertNotRegex(endpoint, r"127\.0\.0\.[12]|localhost|::1")

        pairs = [
            ("player", 23200, "host-a"),
            ("player", 23200, "host-b"),
            ("player", 23201, "host-a"),
            ("player", 23200, "host-a@host-b:23201"),
            ("player", 23201, "host-a@host-b"),
            ("player", 23200, "a|b"),
            ("player", 23200, "a:23201@b"),
            ("player2", 23200, "host-a"),
        ]
        rendered = [f"{slug}:{port}@{host}" for slug, port, host in pairs]
        self.assertEqual(len(rendered), len(set(rendered)))
        self.assertTrue(all(value.startswith("player:") for value in rendered[:7]))
        self.assertFalse(rendered[-1].startswith("player:"))

    def test_only_current_tcp_reader_can_publish_status_or_ack(self):
        server = source("AgentSessionServer")
        accept = block(server, "Task HandleClientAsync(")
        self.ordered(block(accept, "lock (_gate)"), "old = _session;", "old?.Retire();", "_session = session;")
        self.ordered(accept, "CompleteRequests(old)", "ReadLoopAsync(session, token)",
                     "if (ReferenceEquals(_session, activeSession)) _session = null;")
        reader = block(server, "Task ReadLoopAsync(")
        locked = block(reader, "lock (_gate)")
        self.ordered(locked, "current = ReferenceEquals(_session, session) && !session.IsRetired;", "if (current)")
        route = block(locked, "if (current)")
        self.ordered(route, "case StatusFrame status:", "status.SourceGeneration = session.Generation;",
                     "_statuses.Writer.TryWrite(status)")
        self.ordered(route, "case AckFrame ack:", "session.LastAck = ack;")
        self.assertEqual(reader.count("session.LastAck ="), 1)
        self.assertIn("LastAck => _session?.LastAck;", server)

    def test_ack_and_poll_need_command_ownership(self):
        contract = source("IRdpChannelGateway")
        self.assertIn("bool SupportsAck => false;", contract)
        self.assertIn("TryReadAck(string commandId) => null;", contract)
        gateway = source("AgentSessionGateway")
        self.assertIn("bool SupportsAck => true;", gateway)
        self.ordered(block(gateway, " TryReadAck("), "var ack = _server.LastAck;",
                     "string.Equals(ack.Id, commandId, System.StringComparison.Ordinal) ? ack : null;")
        poll = block(source("MainViewModel"), "Task PollChannelAsync(")
        self.ordered(poll, "session.ReadPollSnapshot(commandId,", "await RunOnUiThreadAsync(",
                     "if (!_sessions.Contains(session) || session.CommandId != commandId) return;",
                     "session.ApplyLiveLogs(", "ApplyRemoteStatus(session, snapshot.Status, now, timeout, ApplyChannelTick, UpdateStallPreview, ReportSessionCompletion)")
        dispatch = (APP / 'Application/Runs/RemoteDispatch.cs').read_text(encoding='utf-8-sig')
        self.ordered(block(dispatch, 'void ApplyRemoteStatus('), 'session.Tick(status, now, timeout)',
                     'display(session, tick)', 'preview(session, tick)', 'finally', 'CompletionSignaled: true', 'complete(session, tick)')

    def test_post_transport_fault_fixture_injects_and_observes_actual_callbacks(self):
        fixture = (APP.parents[1] / "tests/Yomori.LogChecks/AgentSessionGatewayFaultOrderingChecks.cs").read_text(encoding="utf-8-sig")
        configure = block(fixture, "private static async Task CheckConfigureTasksFailureAfterTransportAsync(")
        reset = block(fixture, "private static async Task CheckResetStatusFailureAfterTransportAsync(")
        for scenario in (configure, reset):
            callback = block(scenario, "gatewaySent = gateway.WriteCommand(nextCommand, () =>")
            self.ordered(callback, "callbackCount++;", "callbackObservedPreviousStatus =", "confirm();")
            self.assertEqual(scenario.count("callbackCount++;"), 1)
            self.assertEqual(scenario.count("gateway.WriteCommand(nextCommand,"), 1)
            self.assertIn("Assert(!gatewaySent && !sessionSent && transportWritten,", scenario)
            self.assertIn("await ReadCommandAsync(reader, nextId, nextTask.DisplayName, token);", scenario)
        self.assertIn("callbackObservedCapturedMarker = capturedSources.TryGetValue(markerFrame, out _);",
                      block(reset, "gatewaySent = gateway.WriteCommand(nextCommand, () =>"))
        self.assertIn("typeof(ConditionalWeakTable<LogFrame, object>)", reset)
        self.ordered(reset, "projector.Project(markerFrame).Any", "capturedSources.TryGetValue(markerFrame, out _)",
                     "gatewaySent = gateway.WriteCommand(nextCommand, () =>",
                     "Assert(!capturedSources.TryGetValue(markerFrame, out _)")
        lifetime = block(fixture, "private static void CheckCanonicalCaptureIdentityAndLifetime(")
        self.ordered(lifetime, "projector.Project(source)", "first.Count(", "second.Count > 0",
                     "ProjectShortLivedCaptureSource(projector)", "GC.Collect(", "!released.TryGetTarget(out _)",
                     "GC.KeepAlive(projector)", "projector.Reset()")
        self.assertIn("[MethodImpl(MethodImplOptions.NoInlining)]", fixture)
        fault = block(block(fixture, "class OneShotResetFaultAdapter"), "public void Reset()")
        self.ordered(fault, "Interlocked.Increment(ref _resetCalls) == 1",
                     "_taskPipelines.TryGetValue(_sentinelKey, out var sentinel)",
                     "_taskPipelines.Remove(_sentinelKey)", "RemovedSentinelOnFirstReset = true;",
                     "_taskPipelines.Add(_sentinelKey, sentinel);", "ReinsertedSentinelOnFirstReset = true;")
        self.assertIn("resetFault.ReinsertedSentinelOnFirstReset && !taskPipelines.ContainsKey(sentinelKey)", reset)
        self.assertIn("taskPipelines.Remove(sentinelKey);", block(reset, "finally"))
        self.assertIn("ReferenceEquals(retainedPipeline.Pipeline, faultPipeline)", reset)
        self.assertIn("!taskPipelines.ContainsKey(nextTask.DisplayName)", reset)
        self.assertIn("!previous.ResetStatusIfOwned(previousId)", reset)
        self.assertIn("current.ResetStatusIfOwned(nextId)", reset)

        write = block(source("AgentSessionGateway"), "bool WriteCommandCore(")
        self.ordered(write, "_server.SendCommand(frame, out error, generation)", "onTransportWritten?.Invoke();",
                     "ResetStatus(command.Id);", "_logProjector.ConfigureTasks(",
                     "catch (Exception sendError)", "return false;")
        self.assertEqual(write.count("_server.SendCommand("), 1)
        projector = block(source("AgentLogProjector"), "internal void Reset()")
        self.ordered(projector, "_capturedSources.Clear();", "foreach (var entry in _taskPipelines.Values) entry.Pipeline.Reset();")
        pipeline = block(source("ExternalLogPipeline"), "internal void Reset()")
        self.assertIn("try { _adapter?.Reset(); }", pipeline)
        self.assertIn("catch (Exception error)", pipeline)

    def test_old_command_cannot_release_the_current_log_model(self):
        finish = block(source("RdpChannelSession"), "void MarkCompletionReported()")
        self.ordered(finish, "if (_completionReported) return;", "_completionReported = true;",
                     "var commandId = CommandId;", "CommandId = null;", "_gateway.EndLogAnalysis(commandId)",
                     '"dispatch.release-command-log-analysis", error, commandId')
        end = block(source("AgentSessionGateway"), "void EndLogAnalysis(")
        self.ordered(block(end, "lock (_gate)"),
                     "if (!string.Equals(commandId, _currentId, StringComparison.Ordinal)) return;",
                     "_captureModelErrors = false;", "ReleaseLogModel(_logProjector);")

    def assert_registry_facade_contract(self, facade, registry, factory):
        code = compact(facade)
        self.assertIn("private readonly ChannelSessionRegistry _registry;", code)
        self.assertEqual(code.count("new ChannelSessionRegistry(log)"), 1)
        for entry in (
            "add => _registry.TimelineArtifactsChanged += value;",
            "remove => _registry.TimelineArtifactsChanged -= value;",
            "ChannelSessionRegistry.EndpointKey(host, slug, port);",
            "=> _registry.StartListeners(channels);",
            "=> _registry.FindExisting(channel);",
            "=> _registry.GetOrCreate(channel, waitForClose);",
            "=> _registry.TryAcquireLease(channel, expectedGateway);",
            "=> _registry.ReconcileBindings(configured, settingsChannel);",
            "=> _registry.UnbindChannel(channelId, expectedKey);",
            "=> _registry.RefreshKey(channel, password);",
            "=> _registry.IsOnline(channel);",
            "=> _registry.IsBusyForDailyPlan(channel);",
            "=> _registry.LastPhaseOf(user);",
            "=> _registry.TryGetServer(channel);",
            "=> _registry.Dispose();",
        ):
            self.assertIn(entry, code)
        self.assertNotRegex(facade, r"\b(?:AgentKeyStore|AgentSessionServer|ThreadPool)\.")
        self.assertNotRegex(facade, r"\bnew\s+(?:AgentSessionGateway|AgentSessionServer|[A-Za-z]*Dictionary)\(")
        self.assertIn("=> ChannelGatewayFactory.CreateGateway(channel, slug, port, EnsureKey, _log, Log, NotifyTimelineArtifactsChanged);", compact(registry))
        self.assertEqual(registry.count("ChannelGatewayFactory.CreateGateway("), 1)
        self.assertNotRegex(registry, r"\bnew\s+(?:AgentSessionGateway|AgentSessionServer)\(")
        self.assertIn("KeyPreparation EnsureKey", factory)
        self.assertNotRegex(factory, r"\b(?:_gateways|_channelEndpoints|_activeLeases|_closingEndpoints|AgentKeyStore)\b")

    def test_all_public_session_entries_delegate_to_one_registry_and_concrete_factory(self):
        facade = source("AgentSessionManager")
        registry = source("ChannelSessionRegistry")
        factory = source("ChannelGatewayFactory")
        self.assert_registry_facade_contract(facade, registry, factory)
        for before, after in (
            ("_registry.GetOrCreate(channel, waitForClose)", "null"),
            ("_registry.Dispose();", "GC.SuppressFinalize(this);"),
            ("_registry.TryAcquireLease(channel, expectedGateway)", "null"),
            ("_registry.TimelineArtifactsChanged -= value", "_registry.TimelineArtifactsChanged += value"),
        ):
            mutant = facade.replace(before, after, 1)
            self.assertNotEqual(mutant, facade)
            with self.assertRaises(AssertionError):
                self.assert_registry_facade_contract(mutant, registry, factory)
        mutant = registry.replace("port, EnsureKey, _log, Log, NotifyTimelineArtifactsChanged", "port, UnsafeWriteKey, _log, Log, NotifyTimelineArtifactsChanged", 1)
        self.assertNotEqual(mutant, registry)
        with self.assertRaises(AssertionError):
            self.assert_registry_facade_contract(facade, mutant, factory)

    def test_logchecks_links_the_production_release_component_once(self):
        import xml.etree.ElementTree as ET
        project = APP.parents[1] / "tests/Yomori.LogChecks/Yomori.LogChecks.csproj"
        nodes = ET.parse(project).getroot().iter("Compile")
        paths = [part.replace("\\", "/") for node in nodes
                 for part in node.attrib.get("Include", "").split(";")]
        self.assertEqual(sum(path.endswith("/AgentSessionManager.cs") for path in paths), 1)
        self.assertEqual(sum(path.endswith("/ChannelSessionRelease.cs") for path in paths), 1)
        self.assertEqual(sum(path.endswith("/ChannelSessionRegistry.cs") for path in paths), 1)
        self.assertEqual(sum(path.endswith("/ChannelGatewayFactory.cs") for path in paths), 1)
        release = source("ChannelSessionRelease")
        self.assertIn("internal static class ChannelSessionRelease", release)

    def test_listener_and_gateway_failures_are_attributed_separately(self):
        manager = session_lifecycle_source()
        self.ordered(block(source("ChannelSessionRelease"), "void Close("), "CloseListener(gateway.Server);",
                     "try { gateway.Dispose(); }", "catch (Exception error)",
                     'FailureLog.Write("agent-manager.close-gateway", error, gateway.Server.ChannelId, gateway.Port)')
        self.ordered(block(source("ChannelSessionRelease"), "void CloseListener("), "try { server.Dispose(); }", "catch (Exception error)",
                     'FailureLog.Write("agent-manager.close-listener", error, server.ChannelId, server.BoundPort)')
        self.ordered(block(source("AgentSessionServer"), "void Dispose()"), "session?.Retire();",
                     "_session = null;", "_listener?.Stop();", '"agent-server.stop-listener"',
                     "CompleteRequests(session);", "session.Close(", '"agent-server.accept-stop-timeout"')


if __name__ == "__main__":
    unittest.main()
