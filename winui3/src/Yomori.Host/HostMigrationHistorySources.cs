using System.Text.Json.Nodes;
using Yomori.Models;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed record LegacyStatsFeed(string Origin, bool Bridge, string? Summary, string[] Runs);
internal sealed record LegacyStatsSnapshot(string Root, LegacyStatsFeed[] Feeds, string[] Files, string Digest,
    Dictionary<string, string> LocalAccounts);

internal sealed partial class MigrationStore
{
    private readonly string? _historyRoot;
    private sealed record HistoryClaim(string Id, string Host, string User, string Bridge, bool Enabled, bool Stable)
    {
        internal string Slug => RdpChannelPaths.Slug(User);
    }

    private static string? SharedHistoryRoot()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(common) ? null : Path.Combine(common, "Yomori");
    }

    private static HistoryClaim[] HistoryClaims(RdpConfig config, JsonObject raw)
    {
        // Sanitize may have replaced missing or duplicate IDs with random values. Such an ID
        // cannot bind a preview to a durable account, even if its current display name matches.
        static JsonNode? Field(JsonObject? obj, string name) => obj?.FirstOrDefault(p => Same.Equals(p.Key, name)).Value;
        var channels = Field(Field(raw, "rdp") as JsonObject, "channels") as JsonArray;
        var claims = new List<HistoryClaim>();
        for (int i = 0; i < config.Channels.Count; i++)
        {
            var ch = config.Channels[i];
            if (!ch.IsConfigured) continue;
            bool stable = channels == null ? ch.Id == RdpChannel.LegacyDefaultId && Same.Equals(ch.User, config.TargetUser)
                : i < channels.Count && Same.Equals(ch.Id, Field(channels[i] as JsonObject, "id")?.GetValue<string>()?.Trim());
            claims.Add(new(ch.Id, ch.Host, ch.User, ch.BridgePath, ch.Enabled, stable));
        }
        if (!claims.Any(c => c.Enabled) && !string.IsNullOrWhiteSpace(config.TargetUser))
            claims.Add(new(RdpChannel.LegacyDefaultId, config.TargetHost, config.TargetUser, config.BridgePath, true, true));
        return claims.ToArray();
    }

    private static MigrationConflict UnknownHistory() => new(
        "旧统计来源无法唯一核实。请核对原安装、通道标识、账户与默认桥目录，未自动归入该来源。");

    private static bool IsAccountSegment(string value)
    {
        if (value.Length is 0 or > 32 || value != value.Trim() || value.EndsWith('.') ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || value.Contains('~')) return false;
        var device = value.Split('.')[0].TrimEnd().ToUpperInvariant();
        return device is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(device.Length == 4 && (device[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(device[3]));
    }

    private static bool LocalHistoryTarget(string host)
    {
        // IsLocal's general UI heuristic also accepts names starting with "127.". Do not
        // treat such a name as a loopback address when deciding whether to open a slot.
        if (!RdpTargets.IsLocal(host, Environment.MachineName, Array.Empty<string>())) return false;
        var address = host.Split(':', 2)[0];
        return Same.Equals(address, Environment.MachineName) ||
            System.Net.IPAddress.TryParse(address, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    // Only the fixed machine root is probed. A configured custom/remote path is never opened.
    // The account leaf is matched exactly (case-insensitively on Windows), never by enumerating
    // other accounts or by picking another name which happens to have the same slug.
    private LegacyStatsSnapshot? HistorySnapshot(Origin source, IEnumerable<Origin> sources, MigrationLease leases)
    {
        var claims = source.Claims.Where(c => c.Enabled).ToArray();
        if (claims.Length == 0) return null;
        if (!source.Registered || string.IsNullOrEmpty(_historyRoot) || !Path.IsPathFullyQualified(_historyRoot) ||
            _historyRoot.StartsWith(@"\\", StringComparison.Ordinal)) throw UnknownHistory();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_historyRoot));
        string bridgeRoot = Path.Combine(root, RdpChannelPaths.BridgeFolderName);
        var candidates = sources.SelectMany(s => s.Claims).ToArray();
        var owners = candidates.ToLookup(c => c.Slug, Same);
        var localAccounts = new Dictionary<string, string>(Same);
        var dirs = new List<(string Origin, string Folder, bool Bridge)>();
        foreach (var c in claims)
        {
            int slash = c.User.LastIndexOf('\\');
            if (slash != c.User.IndexOf('\\') || slash == 0 ||
                slash > 0 && c.User[..slash] != "." && !IsAccountSegment(c.User[..slash])) throw UnknownHistory();
            string account = c.User[(slash + 1)..];
            string bridge = RdpChannelPaths.AgentBridgeDir(c.User, bridgeRoot);
            if (!c.Stable || owners[c.Slug].Count() != 1 || !IsAccountSegment(account) || !IsAccountSegment(c.Slug) ||
                candidates.Any(other => !ReferenceEquals(other, c) && Same.Equals(other.Bridge.Trim(), bridge)) ||
                c.Slug == RdpChannelPaths.FallbackSlug && !Same.Equals(account, c.Slug) ||
                !string.IsNullOrWhiteSpace(c.Bridge) && !Same.Equals(c.Bridge.Trim(), bridge)) throw UnknownHistory();
            string origin = Fingerprint(new { source.View.Choice, c.Id, c.Host, c.User });
            dirs.Add((origin, bridge, true));
            // No DNS or remote disk probes. Only a positively identified local target has slots.
            if (!LocalHistoryTarget(c.Host)) continue;
            localAccounts.Add(account, origin);
            foreach (string slot in new[] { "agent", "agent_b" })
                dirs.Add((origin, Path.Combine(root, slot, "runtime_stats", account), false));
        }

        var scope = new HistoryReadScope(leases);
        var feeds = new List<LegacyStatsFeed>();
        var files = new SortedSet<string>(Same);
        foreach (var (origin, folder, bridge) in dirs)
        {
            if (!scope.DirectoryExists(folder)) continue;
            Owned(folder);
            var summary = Path.Combine(folder, bridge ? "stats.json" : "runtime_history.json");
            bool hasSummary = scope.FileExists(summary);
            if (hasSummary) files.Add(summary);
            var runs = new List<string>();
            string directory = bridge ? Path.Combine(folder, "runtime_runs") : folder;
            if (scope.DirectoryExists(directory))
            {
                if (bridge) Owned(directory);
                string pattern = bridge ? "run-*.json" : "session_*.json";
                foreach (var file in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).Order(Same))
                {
                    var name = Path.GetFileName(file);
                    if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                        !name.StartsWith(bridge ? "run-" : "session_", StringComparison.OrdinalIgnoreCase)) continue;
                    if (bridge && (name.Length != 73 || !name[4..^5].All(char.IsAsciiHexDigit)))
                        throw new MigrationConflict("旧桥统计的批次文件名无法核验，请核对原件。");
                    if (!scope.FileExists(file) || !files.Add(file)) throw Changed();
                    runs.Add(file);
                }
            }
            if (hasSummary || runs.Count != 0) feeds.Add(new(origin, bridge, hasSummary ? summary : null, runs.ToArray()));
        }
        // Include lower-priority copies too. An empty or missing bridge becoming available
        // after preview changes the input set even if the previously selected file survived.
        var digest = Fingerprint(new { Version = 1, source.Digest, dirs = dirs.Select(d => new { d.Origin, d.Folder, d.Bridge }),
            files = files.Select(path => new { path, stamp = Stamp(path) }) });
        return new(root, feeds.ToArray(), files.ToArray(), digest, localAccounts);
    }

    private Inventory WithHistory(Inventory inventory)
    {
        var sources = inventory.Sources.ToArray();
        for (int i = 0; i < sources.Length; i++)
        {
            var source = sources[i];
            if (source.Id.HasValue || !source.View.Selectable) continue;
            try
            {
                using var leases = new MigrationLease();
                var snapshot = HistorySnapshot(source, sources, leases);
                if (snapshot == null) continue;
                var details = source.View.Details + $" 旧桥及代理副本统计共 {snapshot.Files.Length} 个候选文件，按来源去重。";
                sources[i] = source with { HistoryDigest = snapshot.Digest, View = source.View with { Details = details.Trim() } };
            }
            catch (Exception error) when (error is MigrationConflict or IOException or UnauthorizedAccessException)
            {
                string reason = error is MigrationConflict conflict ? conflict.Message : "无法核对旧统计目录、权限或文件占用。";
                sources[i] = source with { View = source.View with { Details = reason, Selectable = false } };
            }
        }
        if (sources.SequenceEqual(inventory.Sources)) return inventory;
        var preview = Fingerprint(new { inventory.Preview, histories = sources.Select(s => new { s.HistoryDigest, s.View.Selectable }) });
        return inventory with { Sources = sources, Preview = preview };
    }

    private void VerifyHistoryBackup(Transfer job, LegacyStatsSnapshot? history, bool verifyContents = true)
    {
        if (history is not { Files.Length: > 0 })
        {
            if (job.HistoryIndex != null) throw Changed();
            return;
        }
        if (!Guid.TryParseExact(job.Candidate, "N", out _) || job.HistoryIndex == null) throw Changed();
        var backup = Path.Combine(Transaction(job), job.Candidate, "statistics");
        if (Stamp(Path.Combine(backup, "index.bin")) != job.HistoryIndex) throw Changed();
        if (verifyContents) VerifyArchive(backup);
    }

    private void CheckHistory(Transfer job)
    {
        if (job.Source?.HistoryDigest == null) return;
        using var leases = new MigrationLease();
        var snapshot = RecheckHistory(job, leases);
        VerifyHistoryBackup(job, snapshot, verifyContents: false);
    }

    private LegacyStatsSnapshot? RecheckHistory(Transfer job, MigrationLease leases)
    {
        if (job.Source is not { Id: null } source) return null;
        var sources = LegacySources(job.Manual, job.Day);
        var current = sources.SingleOrDefault(s => Same.Equals(s.Path, source.Path));
        if (current == null || current.Digest != source.Digest) throw Changed();
        // A transaction created before bridge capture does not authorize opening the
        // shared files. Revert runs before this check and never requires the bridge.
        if (source.HistoryDigest == null && current.Claims.Any(c => c.Enabled))
            throw new MigrationConflict("旧事务未确认桥统计范围。请撤回本次切换后重新预览，原件已保留。");
        var snapshot = HistorySnapshot(current, sources, leases);
        if (snapshot?.Digest != source.HistoryDigest) throw Changed();
        return snapshot;
    }
}
