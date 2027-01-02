using Yomori.Contracts;
using Yomori.Services;

// No windows or real data. Only the shape needed at the boundary of the linked
// production reader, history projection, channel labels and trend is supplied.
namespace Yomori.Services
{
    internal static class RuntimeStatsTimeline { internal const int TrendDays = 60; }
    internal sealed class RuntimeRecord
    {
        internal string SessionId { get; init; } = "";
        internal string TaskName { get; init; } = "";
        internal int TaskIndex { get; init; }
        internal string Status { get; init; } = "";
        internal long ElapsedSeconds { get; init; }
    }
    internal sealed record RuntimeStatsRun(string Source, DateTime CompletedAt, RuntimeRecord Record)
    {
        internal string Channel { get; init; } = "";
        internal string Status => Record.Status;
        internal long Seconds => Record.ElapsedSeconds;
    }
}

namespace Yomori.ViewModels
{
    internal interface IStatsPage
    {
        event Action? StatsUpdated;
        event Action? StatsRefreshFailed;
        IReadOnlyList<RuntimeStatsRun> StatsRuns { get; }
        DateTime StatsThrough { get; }
        bool HasStatsTimeline { get; }
        IReadOnlyList<string> CaptureStatsPageSourceLabels();
        void RefreshStats();
        void ReleaseUnusedTimeline();
    }

    internal sealed partial class HostPageModels(Guid epoch, Func<Command, Reply> send) : IStatsPage, IDisposable
    {
        private readonly CancellationTokenSource _historyLifetime = new();
        private readonly Guid _historyEpoch = epoch;
        private bool _detached;
        private Snapshot? Current => null;
        private bool HistoryCurrent(Guid id) => id == _historyEpoch && !_detached;
        private HistoryReader HistoryBackend() => new(_historyEpoch, (command, _) => Task.FromResult(send(command)));
        internal void InvalidateDay() => _historyCacheDay = DateTime.MinValue;
        internal int RetainedTasks => _historyCompleted.Values.Sum(rows => rows.Length);
        internal void Disconnect() => _historyLifetime.Cancel();
        public void Dispose()
        {
            _detached = true;
            _historyLifetime.Cancel();
            _historyLifetime.Dispose();
        }
    }
}
