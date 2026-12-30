using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using CleanupResult = Yomori.Services.ScriptRunner.CleanupResult;

namespace Yomori.Services.Scripting;

/// <summary>脚本进程身份、归属与清理内核；业务清理范围仍由 ScriptRunner 决定。</summary>
internal static class ScriptTaskProcess
{
    // PID 只用于索引。生存期、会话和镜像一起标识进程，另持有原始句柄直到复查结束。
    internal readonly record struct ProcessIdentity(int Pid, long Created, uint SessionId, string ImageName);

    internal sealed class CleanupTargets(IEnumerable<ProcessIdentity> identities, bool complete)
    {
        public IReadOnlyList<ProcessIdentity> Identities { get; } = Array.AsReadOnly(identities.Distinct().ToArray());
        public bool Complete { get; } = complete;
    }

    /// <summary>仅接受一次直接启动。后代必须有已登记的同一父实例，名称和窗口从不建立归属。</summary>
    internal sealed class TaskProcessTracker(IEnumerable<int> before, bool complete, long launchedAt, uint sessionId)
    {
        private readonly HashSet<int> _before = new(before);
        private readonly Dictionary<int, ProcessIdentity> _owned = new();
        private readonly Dictionary<int, int> _depth = new();
        private ProcessIdentity? _root;

        public bool Register(ProcessIdentity root)
        {
            if (_root.HasValue || !Eligible(root)) return false;
            _root = root;
            _owned.Add(root.Pid, root);
            _depth.Add(root.Pid, 0);
            return true;
        }

        public bool Observe(ProcessIdentity child, ProcessIdentity parent)
        {
            if (!_owned.TryGetValue(parent.Pid, out var owner) || owner != parent || !Eligible(child) ||
                child.Created < parent.Created || _owned.ContainsKey(child.Pid)) return false;
            _owned.Add(child.Pid, child);
            _depth.Add(child.Pid, _depth[parent.Pid] + 1);
            return true;
        }

        private bool Eligible(ProcessIdentity id) => complete && launchedAt > 0 && _before.Count != 0 && id.Pid > 0 &&
            !_before.Contains(id.Pid) && id.Created >= launchedAt && id.SessionId == sessionId &&
            !string.IsNullOrWhiteSpace(id.ImageName);

        public bool Owns(int pid) => _owned.ContainsKey(pid);
        public bool Owns(ProcessIdentity id) => _owned.TryGetValue(id.Pid, out var owner) && owner == id;
        public uint SessionId => sessionId;
        public int Depth(ProcessIdentity id) => _depth[id.Pid];
        public IEnumerable<ProcessIdentity> Owned => _owned.Values;

        public CleanupTargets Snapshot(Func<ProcessIdentity, bool> matches, bool includeRoot, bool complete)
        {
            var hits = _owned.Values.Where(id => id == _root ? includeRoot : matches(id));
            return new CleanupTargets(hits.OrderByDescending(Depth), complete && _root.HasValue);
        }
    }

    internal static class TaskCleanupService
    {
        // 操作前和操作后使用同一只读列表。null 是查询失败，不能当成已退出。
        public static CleanupResult Stop(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive,
            Action<ProcessIdentity> terminate, string stage, string correlation)
        {
            if (!targets.Complete || targets.Identities.Count == 0) return new CleanupResult(false, stage, correlation);
            var complete = true;
            foreach (var id in targets.Identities)
            {
                try
                {
                    var alive = isAlive(id);
                    if (!alive.HasValue) complete = false;
                    if (alive is true) terminate(id);
                }
                catch (Exception error)
                {
                    complete = false;
                    FailureLog.Write("script-cleanup.stop-target", error, correlation, id.Pid);
                }
            }
            var empty = VerifyEmpty(targets, isAlive, correlation);
            return new CleanupResult(complete && empty, stage, correlation);
        }

        internal static bool VerifyEmpty(CleanupTargets targets, Func<ProcessIdentity, bool?> isAlive, string correlation)
        {
            var empty = targets.Complete && targets.Identities.Count > 0;
            foreach (var id in targets.Identities)
            {
                try
                {
                    if (isAlive(id) is false) continue;
                    empty = false;
                    FailureLog.Write("script-cleanup.exit-unconfirmed", correlation: correlation, code: id.Pid);
                }
                catch (Exception error)
                {
                    empty = false;
                    FailureLog.Write("script-cleanup.verify-target", error, correlation, id.Pid);
                }
            }
            return empty;
        }

        internal static bool IsCompleteEmpty(CleanupTargets targets) =>
            targets.Complete && targets.Identities.Count == 0;
    }

    /// <summary>只在首次取证时按 PID 打开句柄。终止和复查都通过同一个句柄，绝不按 PID 重开。</summary>
    internal sealed class PinnedProcesses(string correlation) : IDisposable
    {
        private readonly Dictionary<int, (ProcessIdentity Id, Process Process)> _pins = new();
        private readonly Dictionary<int, FailureLog.RepeatedFailure> _queryFailures = new();
        public bool Complete { get; private set; } = true;

        public ProcessIdentity? Track(ProcessSnapshotEntry item, long observedAt)
        {
            if (_pins.TryGetValue(item.Pid, out var known)) return known.Id;
            Process? process = null;
            var stage = "resolve-candidate";
            try
            {
                process = Process.GetProcessById(item.Pid);
                stage = "read-candidate-identity";
                var handle = process.SafeHandle.DangerousGetHandle();
                if (!NativeMethods.GetProcessTimes(handle, out var created, out _, out _, out _) ||
                    !NativeMethods.ProcessIdToSessionId((uint)item.Pid, out var session))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                var path = new StringBuilder(32768);
                var length = (uint)path.Capacity;
                if (!NativeMethods.QueryFullProcessImageNameW(handle, 0, path, ref length))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                var image = Path.GetFileName(path.ToString());
                // observedAt 在拍快照之前取得，拒绝拍照与开句柄之间复用该 PID 的进程。
                if (created <= 0 || created > observedAt || image.Length == 0 ||
                    (item.Name.Length != 0 && !string.Equals(item.Name, image, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("进程身份与快照不一致。");
                var identity = new ProcessIdentity(item.Pid, created, session, image);
                _pins.Add(item.Pid, (identity, process));
                process = null;
                EndQueryFailure(item.Pid, recovered: true);
                return identity;
            }
            catch (ArgumentException) when (process is null)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.script-runner.track.12edb869", handledRoute: true);
                // The PID disappeared between the snapshot and GetProcessById.
                EndQueryFailure(item.Pid, recovered: false);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.script-runner.track.ffcf95d8", handledRoute: true);
                ReportQueryFailure(item.Pid, stage, ex);
            }
            finally { process?.Dispose(); }
            Complete = false;
            return null;
        }

        private void ReportQueryFailure(int pid, string stage, Exception error)
        {
            if (!_queryFailures.TryGetValue(pid, out var failure))
                _queryFailures[pid] = failure = new FailureLog.RepeatedFailure($"script-cleanup.{stage}", pid, correlation);
            failure.Report(error);
        }

        private void EndQueryFailure(int pid, bool recovered)
        {
            if (_queryFailures.Remove(pid, out var failure)) failure.End(recovered);
        }

        public bool? IsAlive(ProcessIdentity id)
        {
            if (!_pins.TryGetValue(id.Pid, out var pin) || pin.Id != id) return null;
            return !pin.Process.HasExited;
        }

        public void RequestExit(ProcessIdentity id)
        {
            var pin = _pins[id.Pid];
            if (pin.Id != id || id.Pid == Environment.ProcessId) throw new InvalidOperationException("进程身份不匹配。");
            if (pin.Process.HasExited) return;
            pin.Process.Kill();
        }

        public void Terminate(ProcessIdentity id)
        {
            RequestExit(id);
            if (!_pins[id.Pid].Process.WaitForExit(2000))
                FailureLog.Write("script-cleanup.wait-target-timeout", correlation: correlation, code: id.Pid, elapsedMs: 2000);
        }

        public void Dispose()
        {
            foreach (var failure in _queryFailures.Values) failure.End(recovered: false);
            foreach (var (pid, pin) in _pins)
            {
                try { pin.Process.Dispose(); }
                catch (Exception error) { FailureLog.Write("script-cleanup.release-candidate", error, correlation, pid); }
            }
        }
    }
}
