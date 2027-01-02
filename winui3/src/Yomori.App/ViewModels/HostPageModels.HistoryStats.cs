using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.ViewModels;

internal interface IChannelTotalsPage
{
    CancellationToken HistoryConnection { get; }
    Task<string[]> ReadChannelTotalsAsync(CancellationToken ct);
}

internal sealed partial class HostPageModels : IChannelTotalsPage
{
    private DateTime _historyDay = DateTime.Today, _historyThrough = DateTime.Today;
    private readonly Dictionary<string, RuntimeStatsRun[]> _historyCompleted = new(StringComparer.Ordinal);
    private DateTime _historyCacheDay;
    private RuntimeStatsRun[] _historyStats = [];
    private bool _historyStatsReady, _historyStatsAttached, _historyStatsReading, _historyStatsNext;
    private event Action? _historyStatsUpdated, _historyStatsFailed;
    private CancellationTokenSource? _historyStatsView;
    private LegacyStatsPage? _historyLegacy;
    internal string HistoryLegacyText { get; private set; } = "";

    event Action? IStatsPage.StatsUpdated { add => _historyStatsUpdated += value; remove => _historyStatsUpdated -= value; }
    event Action? IStatsPage.StatsRefreshFailed { add => _historyStatsFailed += value; remove => _historyStatsFailed -= value; }
    IReadOnlyList<RuntimeStatsRun> IStatsPage.StatsRuns => _historyStats;
    DateTime IStatsPage.StatsThrough => _historyThrough;
    bool IStatsPage.HasStatsTimeline => _historyStatsReady;
    CancellationToken IChannelTotalsPage.HistoryConnection => HistoryConnection;
    async Task<string[]> IChannelTotalsPage.ReadChannelTotalsAsync(CancellationToken ct)
    {
        using var view = CancellationTokenSource.CreateLinkedTokenSource(ct, _historyLifetime.Token);
        var totals = await HistoryBackend().TotalsAsync(view.Token);
        view.Token.ThrowIfCancellationRequested();
        return totals.Select(t =>
        {
            var name = HostShellProjection.Name(Current, t.Channel);
            if (t.Channel.Length > 0 && name != t.Channel) name += $" · {t.Channel}";
            return $"{name}\n完成 {t.Completed:N0} · 异常 {t.Failed:N0} · 停止 {t.Stopped:N0} · 待核实 {t.Uncertain:N0} · 累计 {t.DurationMs / 1000d:N1} 秒";
        }).ToArray();
    }

    IReadOnlyList<string> IStatsPage.CaptureStatsPageSourceLabels() => _historyStats.Select(r => r.Source)
        .Concat(Current?.Profile?.Channels.Select(c => HistoryReader.Channel(c.Id)) ?? []).Distinct().ToArray();
    void IStatsPage.RefreshStats()
    {
        _historyStatsAttached = true;
        HistoryRefreshStats();
    }
    void IStatsPage.ReleaseUnusedTimeline()
    {
        _historyStatsAttached = _historyStatsNext = _historyStatsReady = false;
        _historyStatsView?.Cancel();
        _historyCompleted.Clear();
        _historyStats = [];
    }

    private async void HistoryRefreshStats()
    {
        if (_historyStatsReading) { _historyStatsNext = true; return; }
        _historyStatsReading = true;
        try
        {
            do
            {
                _historyStatsNext = false;
                using var view = CancellationTokenSource.CreateLinkedTokenSource(_historyLifetime.Token);
                _historyStatsView = view;
                try
                {
                    var reader = HistoryBackend();
                    var through = DateTime.Today;
                    var start = through.AddDays(1 - RuntimeStatsTimeline.TrendDays);
                    var history = await reader.HistoryAsync(null, view.Token);
                    view.Token.ThrowIfCancellationRequested();
                    // Cache even empty results for settled batches, but keep only the
                    // visible window. Re-evaluate it on a date change in either direction.
                    if (_historyCacheDay != through)
                    {
                        _historyCompleted.Clear();
                        _historyCacheDay = through;
                    }
                    var rows = new List<RuntimeStatsRun>();
                    await HistoryAddLegacyAsync(reader, rows, start, through, view.Token);
                    foreach (var batch in history)
                    {
                        view.Token.ThrowIfCancellationRequested();
                        if (!_historyCompleted.TryGetValue(batch.Batch, out var data))
                        {
                            var activity = await reader.RowsAsync(new("stats-page", Target: batch.Batch), r => r.Activity, view.Token);
                            view.Token.ThrowIfCancellationRequested();
                            data = HistoryStatsRows(batch.Batch, activity)
                                .Where(r => r.CompletedAt >= start && r.CompletedAt.Date <= through).ToArray();
                            if (batch.Finished.HasValue) _historyCompleted[batch.Batch] = data;
                        }
                        rows.AddRange(data);
                    }
                    view.Token.ThrowIfCancellationRequested();
                    if (!_historyStatsAttached || _detached) return;
                    foreach (var expired in _historyCompleted.Keys.Except(history.Select(r => r.Batch)).ToArray()) _historyCompleted.Remove(expired);
                    _historyStats = rows.OrderBy(r => r.CompletedAt).ToArray();
                    _historyThrough = through;
                    _historyStatsReady = true;
                    _historyStatsUpdated?.Invoke();
                }
                catch (Exception)
                {
                    if (!view.IsCancellationRequested && HistoryCurrent(_historyEpoch))
                        FailureLog.Write("history.read-stats", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    if (!view.IsCancellationRequested && !_detached) _historyStatsFailed?.Invoke();
                }
                finally { _historyStatsView = null; }
            } while (_historyStatsNext && _historyStatsAttached && !_detached);
        }
        finally { _historyStatsReading = false; }
    }

    internal static RuntimeStatsRun[] HistoryStatsRows(string batch, IEnumerable<ActivityInfo> activity) => activity
        .Where(row => row.Child == null && row.DurationMs.HasValue)
        .DistinctBy(row => (row.Channel, row.Index))
        .Select(row => new RuntimeStatsRun(HistoryReader.Channel(row.Channel), row.At.LocalDateTime, new RuntimeRecord
        {
            SessionId = batch, TaskName = row.Name, TaskIndex = row.Index, Status = HistoryReader.State(row.State),
            ElapsedSeconds = Math.Max(0, (long)Math.Round(row.DurationMs!.Value / 1000d, MidpointRounding.AwayFromZero))
        }) { Channel = row.Channel }).ToArray();

    internal bool HistoryHasShots => Current?.Profile?.Policy?.Shots == true && HistoryCurrent(_historyEpoch);
    internal CancellationToken HistoryConnection => _historyLifetime.Token;

    private async Task HistoryAddLegacyAsync(HistoryReader reader, List<RuntimeStatsRun> rows, DateTime start,
        DateTime through, CancellationToken ct)
    {
        try
        {
            var archive = _historyLegacy ?? await reader.LegacyAsync(ct);
            ct.ThrowIfCancellationRequested();
            _historyLegacy = archive;
            // Never manufacture a Host run ID or merge cumulative data into dated bars.
            var dated = archive.Rows.Where(r => r.CompletedAt >= start && r.CompletedAt.Date <= through)
                .Select(r => new RuntimeStatsRun($"旧记录 · 来源 {r.Source}", r.CompletedAt, new RuntimeRecord
                {
                    SessionId = $"legacy/{r.Batch}", TaskIndex = r.Ordinal, TaskName = r.Task,
                    ElapsedSeconds = r.Seconds, Status = r.Status
                }) { Channel = $"legacy/{r.Source}" }).ToArray();
            HistoryLegacyText = archive.Count == 0 && archive.Rows.Length == 0 && archive.Undated == 0 ? "" :
                $"旧版累计（全部来源） · {archive.Count:N0} 次 · {Yomori.Helpers.FormatHelper.FormatSeconds(archive.Seconds)}" +
                "。趋势仅计入有日期的明细。" + (archive.Undated > 0 ? $"有 {archive.Undated} 条日期无法核实。" : "");
            rows.AddRange(dated);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (HistoryCurrent(_historyEpoch))
                FailureLog.Write("history.legacy-stats", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            HistoryLegacyText = "旧统计暂时无法核验，当前仅显示后台运行记录。请刷新后重试。";
        }
    }

    internal async Task<byte[]?> HistoryPreviewAsync(RuntimeStatsRun run, CancellationToken ct)
    {
        if (!HistoryHasShots || !_historyStats.Contains(run)) return null;
        var reader = HistoryBackend();
        string batch = run.Record.SessionId;
        var shots = (await reader.ReadAsync(new("shots", Target: batch), ct)).Shots;
        var shot = shots?.Where(s => s.Channel == run.Channel && s.Stage is "log_error" or "before_kill" or "after_kill")
            .OrderByDescending(s => s.Stage == (run.Status == "已超时" ? "before_kill" : "log_error")).FirstOrDefault();
        if (shot == null || shot.Size is < 45 or > 9 * 1024 * 1024) return null;
        var image = new byte[(int)shot.Size];
        for (int offset = 0; offset < image.Length; )
        {
            var part = (await reader.ReadAsync(new("shot-part", Target: batch, Channel: shot.Channel, Name: shot.Stage, Offset: offset), ct)).ImageChunk;
            if (part == null || part.Length == 0 || part.Length > image.Length - offset) return null;
            part.CopyTo(image, offset);
            offset += part.Length;
        }
        return image;
    }

    internal async Task<string> HistoryFindingsAsync(RuntimeStatsRun run, CancellationToken ct)
    {
        if (!_historyStats.Contains(run)) throw new InvalidOperationException("记录已更新，请重新选择。");
        var batch = run.Record.SessionId;
        var reader = HistoryBackend();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _historyLifetime.Token);
        var token = lifetime.Token;
        if (Current?.Active?.Batch == batch) return "批次仍在执行，结束后可整理异常。";
        var lease = Guid.NewGuid();
        try
        {
            var command = new Command("findings", Target: batch, Lease: lease);
            string? phase = null;
            ScriptLine[] rows;
            do
            {
                rows = await reader.RowsAsync(command, reply =>
                {
                    phase = reply.Findings?.Phase;
                    return reply.Findings?.Rows;
                }, token);
                if (phase != "analyzing") break;
                await Task.Delay(650, token);
            } while (true);
            var heading = phase switch
            {
                "cached" => "已复用后台整理结果", "complete" => "后台已完成整理", "rules" => "按日志规则识别",
                _ => "后台模型暂不可用，仅显示已识别的异常和警告"
            };
            var lines = rows.Where(r => r.Channel == run.Channel).Select(HistoryReader.Format).ToArray();
            return heading + Environment.NewLine + (lines.Length > 0 ? string.Join(Environment.NewLine, lines) : "此通道未发现异常日志。执行结果以时间线为准。");
        }
        finally
        {
            // Release even after the page closes, but never send a lease to a replacement Host.
            try { await reader.ReadAsync(new("release-findings", Target: batch, Lease: lease), CancellationToken.None); }
            catch (Exception)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.history.release-findings.dd10fe80", handledRoute: true);
                /* Host also expires a disconnected reader after ten seconds. */
            }
        }
    }
}
