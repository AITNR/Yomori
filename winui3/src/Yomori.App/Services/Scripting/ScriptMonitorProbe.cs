using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Yomori.Models;

namespace Yomori.Services.Scripting;

/// <summary>Read-only monitor sampling and its per-run query diagnostics. Does not own or release processes.</summary>
internal static class ScriptMonitorProbe
{
    internal sealed class MonitorDiagnostics : IDisposable
    {
        private readonly Dictionary<(string Stage, int Pid), FailureLog.RepeatedFailure> _active = new();
        private readonly HashSet<(string Stage, int Pid)> _observed = new();
        private string? _incompleteProbe;
        private int _incompleteObservations;
        private long _probeFailureBegan;
        internal string Id { get; } = Guid.NewGuid().ToString("N")[..12];

        internal void Report(string stage, int pid, int error)
            => Report(stage, pid, new System.ComponentModel.Win32Exception(error));

        internal void Report(string stage, int pid, Exception error)
        {
            var key = (stage, pid);
            if (!_active.TryGetValue(key, out var repeated))
            {
                repeated = new FailureLog.RepeatedFailure(stage, pid, Id);
                _active.Add(key, repeated);
            }
            repeated.Report(error);
            _observed.Add(key);
        }

        internal void EndObservation()
        {
            if (_active.Count == 0) return;
            foreach (var key in _active.Keys.Where(key => !_observed.Contains(key)).ToArray())
            {
                // A candidate can vanish or become irrelevant between scans.
                _active[key].End(recovered: key.Pid == 0 && _observed.Count == 0);
                _active.Remove(key);
            }
            _observed.Clear();
        }

        internal void ObserveProbeResult(string probe, bool complete)
        {
            if (_incompleteProbe is not null && _incompleteProbe != probe) FinishProbeFailure(recovered: false);
            if (complete)
            {
                FinishProbeFailure(recovered: true);
                return;
            }
            if (_incompleteProbe is null)
            {
                _incompleteProbe = probe;
                _probeFailureBegan = Stopwatch.GetTimestamp();
                FailureLog.Write($"script-monitor.{probe}-unconfirmed", correlation: Id, level: FailureLog.Level.Warning);
            }
            if (_incompleteObservations < int.MaxValue) _incompleteObservations++;
        }

        private void FinishProbeFailure(bool recovered)
        {
            if (_incompleteProbe is not { } probe) return;
            var result = recovered ? "recovered" : "ended";
            FailureLog.Write($"script-monitor.{probe}-{result}",
                correlation: Id, level: recovered ? FailureLog.Level.Info : FailureLog.Level.Warning,
                observations: _incompleteObservations,
                elapsedMs: (long)Stopwatch.GetElapsedTime(_probeFailureBegan).TotalMilliseconds);
            _incompleteProbe = null;
            _incompleteObservations = 0;
        }

        public void Dispose()
        {
            FinishProbeFailure(recovered: false);
            foreach (var failure in _active.Values) failure.End(recovered: false);
        }
    }

    internal static (bool Present, string Keyword, bool Complete) IsMonitorPresent(MonitorSpec spec, MonitorDiagnostics diagnostics)
    {
        var complete = true;
        var matchedKeyword = string.Empty;
        var titles = spec.Kind == MonitorKinds.Window ? ProcessHelper.VisibleWindowTitles(out complete, diagnostics.Report) : null;
        foreach (var keyword in spec.Keywords)
        {
            var text = keyword.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var lower = titles is null ? string.Empty : text.ToLowerInvariant();
            bool? hit = spec.Kind switch
            {
                MonitorKinds.Window => titles!.Any(title => title.ToLowerInvariant().Contains(lower)),
                MonitorKinds.Process => ProcessHelper.ObserveProcessKeyword(text, diagnostics.Id, diagnostics.Report),
                MonitorKinds.Cmdline => ProcessHelper.ObserveCommandlineKeyword(text),
                _ => false,
            };

            if (hit is null) complete = false;
            if (hit == true)
            {
                matchedKeyword = text;
                break;
            }
        }

        if (spec.Kind is MonitorKinds.Window or MonitorKinds.Process) diagnostics.EndObservation();
        if (spec.Kind == MonitorKinds.Cmdline) diagnostics.ObserveProbeResult("commandline", complete);
        if (spec.Kind == MonitorKinds.Process) diagnostics.ObserveProbeResult("process", complete);
        return (matchedKeyword.Length != 0, matchedKeyword, complete);
    }
}
