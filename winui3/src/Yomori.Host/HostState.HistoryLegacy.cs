using System.Globalization;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // Migration archives cannot change during this Host's ownership. Read/decrypt
    // once, away from the admission gate. An invalid archive never blocks live stats.
    private Task<LegacyStatsPage>? _historyArchive;
    private Reply LegacyHistoryPage(Guid id, Command command)
    {
        if (command.Offset < 0 || command != new Command("legacy-stats", Offset: command.Offset))
            return Failure(id, "invalid", "history", "旧统计查询无效。", "请刷新统计页。");
        var root = _workspace.Root;
        if (_historyArchive == null)
        {
            var day = _clock.GetLocalNow().Date;
            _historyArchive = Task.Run(() => ReadLegacyHistory(root, day));
        }
        if (!_historyArchive.IsCompleted) return new(id, Position, LegacyStats: new(0, 0, [], Loading: true));
        if (!_historyArchive.IsCompletedSuccessfully)
        {
            _ = _historyArchive.Exception;
            _historyArchive = null;
            return Failure(id, "storage", "history", "旧统计归档无法核验。", "请检查源数据完整性及访问权限。");
        }
        var archive = _historyArchive.Result;
        return new(id, Position, LegacyStats: archive with { Rows = archive.Rows.Skip(command.Offset).Take(Protocol.PageSize).ToArray() },
            More: archive.Rows.Length - command.Offset > Protocol.PageSize);
    }

    private static LegacyStatsPage ReadLegacyHistory(string root, DateTime through)
    {
        var summaries = new HashSet<string>(StringComparer.Ordinal);
        var sources = new Dictionary<string, int>(StringComparer.Ordinal);
        var batches = new HashSet<(string Origin, string Key)>();
        var result = new List<LegacyStatsRow>();
        long count = 0, seconds = 0;
        int undated = 0;
        foreach (var summary in HostMigrationHistory.Summaries(root))
        {
            if (string.IsNullOrWhiteSpace(summary.Origin) || !summaries.Add(summary.Origin)) throw new InvalidDataException();
            foreach (var total in summary.Totals.Values)
            {
                if (total.Count < 0 || total.TotalSeconds < 0) throw new InvalidDataException();
                count = checked(count + total.Count);
                seconds = checked(seconds + total.TotalSeconds);
            }
        }
        foreach (var batch in HostMigrationHistory.Batches(root))
        {
            if (string.IsNullOrWhiteSpace(batch.Origin) || string.IsNullOrWhiteSpace(batch.BatchKey)) throw new InvalidDataException();
            if (!batches.Add((batch.Origin, batch.BatchKey))) continue;
            sources.TryAdd(batch.Origin, sources.Count + 1);
            var source = sources[batch.Origin];
            int ordinal = 0;
            foreach (var row in batch.Rows)
            {
                if (row.ElapsedSeconds < 0) throw new InvalidDataException();
                if (!summaries.Contains(batch.Origin))
                {
                    count = checked(count + 1);
                    seconds = checked(seconds + row.ElapsedSeconds);
                }
                // Legacy time strings are local wall time. Do not silently assign today to an undated row.
                if (!DateTime.TryParseExact(row.Time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var at)) { undated++; continue; }
                if (at.Date < through.AddDays(-59) || at.Date > through) continue;
                if (row.TaskName?.Length > 512 || row.Status?.Length > 128) throw new InvalidDataException();
                result.Add(new(source, batches.Count, ++ordinal, at, row.TaskName ?? "", row.Status ?? "", row.ElapsedSeconds));
            }
        }
        return new(count, seconds, result.ToArray(), undated);
    }
}
