using System.Globalization;
using System.Text.Json;
using Yomori.Services;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

// Read-only archive. Never creates an operation, sends a notice or fabricates Host run IDs.
// A cumulative summary already includes the session files. Keep it separate from batch rows.
internal static class HostMigrationHistory
{
    private const string Folder = "legacy-history";
    internal sealed record Batch(string Origin, string BatchKey, RuntimeRecord[] Rows);
    internal sealed record Summary(string Origin, Dictionary<string, RuntimeHistoryItem> Totals);

    private static readonly JsonSerializerOptions BridgeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    internal static void Capture(string source, string destination, LegacyStatsSnapshot? history, DateOnly day)
    {
        var root = Path.Combine(source, "runtime_stats");
        var output = Path.Combine(destination, Folder);
        var feeds = new List<LegacyStatsFeed>();
        if (history != null) feeds.AddRange(history.Feeds);
        foreach (var directory in Files(root).Where(IsSessionFile).GroupBy(path => Path.GetDirectoryName(path)!, Same))
        {
            string origin;
            if (Same.Equals(directory.Key, root)) origin = Hash(root.ToUpperInvariant());
            else if (history != null && Same.Equals(Path.GetDirectoryName(directory.Key), root) &&
                history.LocalAccounts.TryGetValue(Path.GetFileName(directory.Key), out var account)) origin = account;
            else throw new MigrationConflict("旧统计子目录无法唯一绑定到本机通道，请先核对其来源。");
            var summary = directory.SingleOrDefault(p => Same.Equals(Path.GetFileName(p), "runtime_history.json"));
            feeds.Add(new(origin, false, summary, directory.Where(p => !Same.Equals(p, summary)).ToArray()));
        }

        // Select the cumulative snapshot and the detail feed independently. One logical
        // origin suppresses double counting even when they came from different copies.
        var commands = new Dictionary<string, string>(Same);
        foreach (var group in feeds.GroupBy(feed => feed.Origin, StringComparer.Ordinal))
        {
            foreach (var feed in group)
            {
                if (feed.Summary == null) continue;
                using var input = Open(feed.Summary);
                var totals = JsonSerializer.Deserialize<Dictionary<string, RuntimeHistoryItem>>(input,
                    feed.Bridge ? BridgeOptions : null) ?? throw new InvalidDataException();
                if (totals.Values.Any(value => value == null || value.Count < 0 || value.TotalSeconds < 0)) throw new InvalidDataException();
                if (totals.Count == 0 || totals.Values.All(value => value.Count == 0 && value.TotalSeconds == 0)) continue;
                var copy = new Summary(group.Key, totals);
                Ensure(output);
                string path = Path.Combine(output, "summary-" + group.Key + ".bin");
                Seal(path, copy, false);
                if (Fingerprint(Read<Summary>(path)) != Fingerprint(copy)) throw new InvalidDataException();
                break;
            }

            // Keep all rows of the selected feed. The 60-day window determines fallback
            // priority only. Older-only data is still kept if no feed has recent rows.
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            List<Batch>? first = null, recent = null;
            foreach (var feed in group)
            {
                var batches = ReadBatches(feed, known, commands);
                if (batches.Count == 0) continue;
                first ??= batches;
                if (recent == null && batches.Any(batch => batch.Rows.Any(row => InWindow(row.Time, day)))) recent = batches;
            }
            if (first == null) continue;
            Ensure(output);
            foreach (var copy in recent ?? first)
            {
                string path = Path.Combine(output, "batch-" + copy.BatchKey + ".bin");
                Seal(path, copy, false);
                if (Fingerprint(Read<Batch>(path)) != Fingerprint(copy)) throw new InvalidDataException();
            }
        }
    }

    private static bool IsSessionFile(string path)
    {
        string name = Path.GetFileName(path);
        return Same.Equals(name, "runtime_history.json") || name.StartsWith("session_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Completion(string value, out DateTime at) => DateTime.TryParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out at);

    private static bool InWindow(string value, DateOnly day) => Completion(value, out var at) &&
        day.DayNumber - DateOnly.FromDateTime(at).DayNumber is >= 0 and < 60;

    private static List<Batch> ReadBatches(LegacyStatsFeed feed, Dictionary<string, string> known,
        Dictionary<string, string> commands)
    {
        string origin = feed.Origin;
        var result = new List<Batch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in feed.Runs)
        {
            using var input = Open(file);
            var rows = JsonSerializer.Deserialize<RuntimeRecord[]>(input) ?? throw new InvalidDataException();
            if (rows.Any(row => row == null || row.ElapsedSeconds < 0 || !feed.Bridge && string.IsNullOrWhiteSpace(row.SessionId)))
                throw new MigrationConflict("旧统计缺少可核验的批次，请先核对统计文件。");
            if (rows.Length == 0) continue;
            if (feed.Bridge)
            {
                // The Rust sender does not set SessionId. Its command hash names the whole file.
                if (rows.Any(row => !Completion(row.Time, out _)))
                    throw new MigrationConflict("旧桥统计缺少有效的完成时间，请核对执行明细。");
                var archive = Path.GetFileNameWithoutExtension(file)[4..].ToUpperInvariant();
                if (commands.TryGetValue(archive, out var other) && other != origin)
                    throw new MigrationConflict("同一旧桥批次出现在不同来源，无法自动归属。请核对原件。");
                commands[archive] = origin;
                Add(new Batch(origin, Fingerprint(new { origin, archive }), rows));
                continue;
            }
            foreach (var group in rows.GroupBy(row => row.SessionId, StringComparer.Ordinal))
            {
                string key = Fingerprint(new { origin, group.Key });
                Add(new Batch(origin, key, group.ToArray()));
            }
        }
        return result;

        void Add(Batch copy)
        {
            string key = copy.BatchKey;
            string digest = Fingerprint(copy);
            if (known.TryGetValue(key, out string? previous))
            {
                if (previous != digest) throw new MigrationConflict("同一来源的同一批次存在两份不同统计，未自动合并。");
            }
            else known.Add(key, digest);
            if (seen.Add(key)) result.Add(copy);
        }
    }

    internal static IEnumerable<Batch> Batches(string workspace) => Files(Path.Combine(workspace, Folder))
        .Where(file => Path.GetFileName(file).StartsWith("batch-", StringComparison.Ordinal))
        .Select(file => Read<Batch>(file) ?? throw new InvalidDataException());
    internal static IEnumerable<Summary> Summaries(string workspace) => Files(Path.Combine(workspace, Folder))
        .Where(file => Path.GetFileName(file).StartsWith("summary-", StringComparison.Ordinal))
        .Select(file => Read<Summary>(file) ?? throw new InvalidDataException());
}
