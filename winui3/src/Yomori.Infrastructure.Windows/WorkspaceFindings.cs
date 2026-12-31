using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// The input is the bounded display archive, never RawLogArchive. Consumers hold
// independent leases, so closing a view cannot cancel another view or the live model.
public sealed class WorkspaceFindings(Workspace workspace) : IDisposable
{
    private sealed record Cache(string Key, ScriptLine[] Rows);
    private sealed class Replay(string key)
    {
        public string Key { get; } = key;
        public Dictionary<(int Peer, Guid Lease), long> Readers { get; } = [];
        public CancellationTokenSource Cancel { get; } = new();
        public Task<FindingView> Job { get; set; } = null!;
        public void Stop()
        {
            Cancel.Cancel();
            _ = Job.ContinueWith(_ => Cancel.Dispose(), TaskScheduler.Default);
        }
    }
    private readonly Dictionary<string, Replay> _jobs = new();
    private static bool Failure(ScriptLine line) => line.Kind.ToLowerInvariant() is "taskfail" or "nodefail" or "warn" or "error" or "fail";
    public void Sweep(bool shutdown = false)
    {
        foreach (var (batch, replay) in _jobs.ToArray())
        {
            foreach (var reader in replay.Readers.Where(r => r.Value <= Environment.TickCount64).ToArray()) replay.Readers.Remove(reader.Key);
            if (!shutdown && replay.Readers.Count > 0 && TaskLogModel.ErrorsEnabled) continue;
            replay.Stop();
            _jobs.Remove(batch);
        }
    }
    public void Release(string batch, int peer, Guid lease)
    {
        if (_jobs.TryGetValue(batch, out var replay)) replay.Readers.Remove((peer, lease));
        Sweep();
    }
    public FindingView Read(string batch, int peer, Guid lease, ScriptLine[] lines)
    {
        if (lease == Guid.Empty || !Guid.TryParseExact(batch, "N", out _)) throw new ArgumentException();
        Sweep();
        var known = lines.Where(Failure).ToArray();
        if (!TaskLogModel.ErrorsEnabled || lines.All(Failure)) return new("rules", known);
        var identity = TaskLogModel.Identity;
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, identity, lines })));
        if (_jobs.TryGetValue(batch, out var previous) && previous.Key != key)
        {
            previous.Stop();
            _jobs.Remove(batch);
        }
        if (!_jobs.TryGetValue(batch, out var replay))
        {
            if (_jobs.Count >= 8) return new("busy", known);
            replay = new Replay(key);
            replay.Job = Task.Run(() => AnalyzeAsync(batch, lines, identity, key, known, replay.Cancel.Token));
            _jobs.Add(batch, replay);
        }
        replay.Readers[(peer, lease)] = Environment.TickCount64 + 10000;
        return replay.Job.IsCompletedSuccessfully ? replay.Job.Result : new("analyzing", known);
    }
    private async Task<FindingView> AnalyzeAsync(string batch, ScriptLine[] lines, string identity, string key, ScriptLine[] known, CancellationToken ct)
    {
        try
        {
            var folder = Path.Combine(workspace.Root, "logs");
            Workspace.CheckPath(folder);
            var path = Path.Combine(folder, batch + ".findings.json");
            if (File.Exists(path))
            {
                try
                {
                    var cache = Workspace.Load<Cache>(path);
                    if (cache.Key == key && cache.Rows is { Length: <= 500 }) return new("cached", cache.Rows);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                { FailureLog.Write("workspace.findings-cache", ex, batch, localOnly: true); }
            }
            ct.ThrowIfCancellationRequested();
            using var usage = TaskLogModel.Acquire();
            var session = usage.ActiveSession;
            if (session == null || session.Identity != identity) return new("unavailable", known);
            var results = new List<ScriptLine>();
            var panels = new Dictionary<(string, string), TaskLogPanel>();
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                if (!TaskLogModel.ErrorsEnabled || usage.ActiveSession != session) return new("unavailable", known);
                if (Failure(line)) { results.Add(line); continue; }
                if (!panels.TryGetValue((line.Channel, line.Task), out var panel))
                {
                    panel = new TaskLogPanel(async input => await session.ClassifyAsync(input, ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("模型没有返回结果。"), batch);
                    panels.Add((line.Channel, line.Task), panel);
                }
                Enum.TryParse<ExternalLogKind>(line.Kind, true, out var kind);
                var output = await panel.Prepare(new ExternalLogLine { Text = line.Text, SourceTime = line.Time,
                    Kind = kind, Level = ExternalLogLevel.Info }, line.Task).ConfigureAwait(false);
                if (output.AnalysisErrors.Count > 0 || output.PanelKind is ExternalLogKind.Warn or ExternalLogKind.TaskFail or ExternalLogKind.NodeFail)
                    results.Add(line with { Text = output.AnalysisErrors.FirstOrDefault()?.Text ?? output.PanelText, Kind = output.PanelKind.ToString() });
            }
            ct.ThrowIfCancellationRequested();
            if (!TaskLogModel.ErrorsEnabled || usage.ActiveSession != session) return new("unavailable", known);
            var rows = results.ToArray();
            Workspace.Save(path, new Cache(key, rows));
            return new("complete", rows);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new("cancelled", known); }
        catch (Exception ex)
        {
            FailureLog.Write("workspace.findings", ex, batch, localOnly: true);
            return new("unavailable", known);
        }
    }
    public void Dispose() => Sweep(true);
}
