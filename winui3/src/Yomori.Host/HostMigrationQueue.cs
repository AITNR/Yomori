using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed partial class MigrationStore
{
    private const int MaxQueueRows = 256, MaxQueueTargets = 512;
    private sealed record ApprovedQueue(MigrationQueuePlan Plan, string ResultDigest, string Proof);
    private sealed record QueueProjection(QueueIdentityDecisions Decisions, CalendarDocument Calendar, string Digest);
    private sealed record QueueInput(LegacyQueueSource Source, CalendarDocument Calendar, DailyPlanDocument Daily,
        QueueIdentityView Identities, DateOnly ConversionDay);

    private static bool UnmappedCapture(string root, LegacyQueueSource source, string marker)
    {
        var journal = LegacyQueueSource.Capture(marker).ParseObject();
        var folder = journal["Folder"]?.ToString();
        if (journal["Stage"]?.ToString() != "captured" || folder is not { Length: 24 } ||
            folder.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) return false;
        var backup = Path.Combine(Path.GetDirectoryName(marker)!, folder);
        if (!Exists(backup, true) || Exists(Path.Combine(backup, "explicit-row-mappings.json"))) return false;
        return SameCapture(source, "ConfigHash", "config.v1.json") &&
            SameCapture(LegacyQueueSource.Capture(Path.Combine(root, Legacy)), "V1Hash", "daily_orchestration.v1.json") &&
            SameCapture(LegacyQueueSource.Capture(Path.Combine(root, Calendar)), "V2Hash", Calendar);

        bool SameCapture(LegacyQueueSource live, string field, string file) =>
            live.Digest == journal[field]?.ToString() && live.SameBytes(Path.Combine(backup, file));
    }

    private static bool CanMapQueue(LegacyQueueSource source, JsonObject raw, CalendarDocument calendar,
        DailyPlanDocument daily, HistoricalQueue configuration, bool invalid)
    {
        if (source.Bytes is not { Length: <= TaskEditorWire.Limit } || raw["tasks"] is not JsonArray tasks ||
            tasks.Count > MaxQueueRows * 3 || calendar.Library.Count > MaxQueueTargets ||
            configuration.Tasks.Any(t => !string.IsNullOrEmpty(t.ConcurrentGroup))) return false;
        var rows = LegacyQueueIdentity.Inspect(source, calendar).Rows;
        if (rows.Count is 0 or > MaxQueueRows) return false;
        // Only an identity failure may be deferred. This throwaway object is never projected,
        // imported or exposed as a choice. All non-identity checks run again after Apply.
        var validation = invalid ? raw.DeepClone().AsObject() : null;
        foreach (var row in rows)
        {
            var id = tasks[row.Row]!["daily_plan_id"];
            if (id != null && (id is not JsonValue scalar || !scalar.TryGetValue<string>(out _))) return false;
            if (row.LegacyId.Length > 256 || row.LegacyId.Trim() != row.LegacyId) return false;
            // TaskConfig.Sanitize would otherwise generate fresh identities on each read.
            if (tasks[row.Row]!["subtasks"] is JsonArray steps)
            {
                var known = new HashSet<string>(Same);
                foreach (var step in steps)
                {
                    var key = step?["id"]?.ToString();
                    if (string.IsNullOrWhiteSpace(key) || !known.Add(key.Trim())) return false;
                }
            }
            if (validation != null) validation["tasks"]![row.Row]!["daily_plan_id"] = $"validation-{row.Row}";
        }
        if (validation != null && LegacyQueueSource.ValidateQueue(validation).Count != 0) return false;
        var duplicates = rows.Where(r => r.LegacyId.Length > 0).GroupBy(r => r.LegacyId, Same)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(Same);
        var references = daily.Week.Concat(daily.Days.Values).Concat(daily.Runs.Values.Select(r => r.Snapshot))
            .Where(s => s != null).SelectMany(s => s.Channels).SelectMany(c => c.TaskIds);
        return !references.Any(id => string.IsNullOrWhiteSpace(id) || duplicates.Contains(id.Trim()));
    }

    private static QueueInput ReadQueue(string root, DateOnly day)
    {
        foreach (string name in new[] { Config, Calendar, Legacy })
        {
            var path = Path.Combine(root, name);
            if (Exists(path) && new FileInfo(path).Length > TaskEditorWire.Limit)
                throw new MigrationConflict("单份映射来源超过 32 MiB，已停止转换。");
        }
        var source = LegacyQueueSource.Capture(Path.Combine(root, Config));
        if (ChannelRemovalFiles.Pending(source.Path)) throw Changed();
        var marker = Path.Combine(root, "backups", "calendar-import", "queue-retirement.json");
        if (Exists(marker))
        {
            var journal = LegacyQueueSource.Capture(marker).ParseObject();
            if (journal["Stage"]?.ToString() != "complete")
            {
                if (!UnmappedCapture(root, source, marker)) throw Changed();
                if (!DateOnly.TryParseExact(journal["Day"]?.ToString(), "O", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out day)) throw Changed();
            }
        }
        var v2 = LegacyQueueSource.Capture(Path.Combine(root, Calendar));
        var v1 = LegacyQueueSource.Capture(Path.Combine(root, Legacy));
        var calendar = new CalendarStore(v2.Path).Read();
        var daily = new DailyPlanStore(v1.Path).Read();
        LegacyQueueRetirement.RequireLosslessSource(v2, calendar);
        LegacyQueueRetirement.RequireLosslessSource(v1, daily);
        var identities = LegacyQueueIdentity.Inspect(source, calendar);
        if (identities.Rows.Count is 0 or > MaxQueueRows || calendar.Library.Count > MaxQueueTargets ||
            identities.Definitions.Any(d => d.Key.Length > 256)) throw Changed();
        return new(source, calendar, daily, identities, day);
    }

    private static string QueueKey(string id) => Hash("definition:" + id);
    private static string QueueLabel(string name) => name.Count(char.IsLetterOrDigit) < 2 ? "未命名" : Mask(name);
    private static string ScriptHint(string? path) => string.IsNullOrWhiteSpace(path)
        ? "无脚本路径" : "路径标识 " + Hash(path.ToUpperInvariant())[..8];
    private static MigrationQueueView QueueView(QueueInput input, DateOnly day, string choice)
    {
        var view = input.Identities;
        var raw = input.Source.ParseObject()["tasks"]!.AsArray();
        var rows = view.Rows.Select(r =>
        {
            var scope = raw[r.Row]!["channel_id"]?.ToString();
            var channel = string.IsNullOrEmpty(scope) ? "本地" : $"通道 {Hash(scope)[..8]}";
            var legacy = r.LegacyId.Length == 0 ? "缺少旧标识" : "旧标识 " + Hash(r.LegacyId)[..8];
            var script = ScriptHint(raw[r.Row]!["script_path"]?.ToString());
            return new MigrationQueueRow(r.Row, $"第 {r.Row + 1} 行 · {QueueLabel(r.Name)} · {channel} · {legacy} · {script}");
        }).ToArray();
        var targets = view.Definitions.Select((d, i) =>
        {
            var definition = input.Calendar.Library.Single(t => t.Id == d.Key);
            var key = QueueKey(d.Key);
            return new MigrationQueueTarget(key, $"定义 {i + 1} · {QueueLabel(definition.Task.DisplayName)} · {Hash(d.Key)[..8]} · {ScriptHint(definition.Task.ScriptPath)}");
        }).ToArray();
        return new(choice, view.SourceHash, view.Revision, day, rows, targets);
    }

    private static QueueProjection ProjectQueue(QueueInput input, MigrationQueuePlan plan, DateOnly day)
    {
        var ids = input.Identities;
        if (plan.SourceHash != ids.SourceHash || plan.Revision != ids.Revision || plan.Day != day ||
            plan.Choices == null || plan.Choices.Length != ids.Rows.Count) throw Changed();
        var targets = ids.Definitions.ToDictionary(d => QueueKey(d.Key), d => d.Key, StringComparer.Ordinal);
        var selections = new List<QueueIdentityChoice>();
        for (int i = 0; i < ids.Rows.Count; i++)
        {
            var choice = plan.Choices[i];
            if (choice == null || choice.Row != ids.Rows[i].Row || choice.Target == null) throw Changed();
            string? existing = null;
            if (choice.Target != "new" && !targets.TryGetValue(choice.Target, out existing)) throw Changed();
            selections.Add(new(choice.Row, existing));
        }
        var decisions = new QueueIdentityDecisions(ids.SourceHash, ids.Revision, selections);
        var raw = input.Source.ParseObject();
        var linked = LegacyQueueIdentity.Apply(input.Source, raw, input.Calendar, input.Daily, decisions, includeReceipts: true);
        if (LegacyQueueSource.ValidateQueue(raw).Count != 0) throw Changed();
        var projected = ConfigManager.ProjectHistoricalQueue(raw);
        var scopes = new[] { new CalendarImportScope(TaskScopePlanner.LocalScopeId, projected.LocalExecutionEnabled) }
            .Concat(projected.Rdp.Channels.Select(c => new CalendarImportScope(c.Id, c.Enabled)));
        var result = CalendarImport.Preview(input.Calendar, projected.Tasks, input.Daily, scopes, true,
            input.ConversionDay, retireLegacyQueues: true, explicitlyLinked: linked);
        if (!result.CanRetire || result.RuleDifferences ||
            result.Document.Library.Count != input.Calendar.Library.Count + selections.Count(s => s.DefinitionId == null))
            throw new MigrationConflict("所选关联仍有定义、规则或历史冲突。请重新选择，原件未改动。");
        var expected = result.Document;
        expected.Normalize();
        if (Fingerprint(expected) != Fingerprint(input.Calendar)) expected.Revision = checked(input.Calendar.Revision + 1);
        return new(decisions, expected, Fingerprint(expected));
    }

    private static string QueueProof(Inventory inventory, Origin origin, MigrationQueuePlan plan, QueueProjection result) =>
        Fingerprint(new { inventory.Preview, origin.View.Choice, origin.Digest, inventory.Day, plan, Result = result.Digest });

    private MigrationResult ReviewQueue(MigrationRequest request, string? manual, Guid? bound, Authority? owner)
    {
        var inventory = WithHistory(Discover(manual));
        var origin = inventory.Sources.SingleOrDefault(s => s.View.Choice == request.Choice);
        if (inventory.Preview != request.Preview || inventory.BoundId != bound ||
            origin is not { NeedsUpgrade: true, View: { NeedsMapping: true, Selectable: true, Pending: 0 } } ||
            LeavesUnresolvedProxy(bound, owner?.Target, origin.Id) ||
            bound.HasValue && inventory.Sources.Any(s => s.Id == bound && s.View.Pending > 0)) throw Changed();
        var input = ReadQueue(origin.Path, inventory.Day);
        if (Digest(origin.Path, origin.Id.HasValue) != origin.Digest || Exists(Pending)) throw Changed();
        if (request.Action == "map")
            return new(Build, "map", Preview: inventory.Preview, Sources: [origin.View], Queue: QueueView(input, inventory.Day, origin.View.Choice));
        var plan = request.Queue ?? throw Changed();
        var projection = ProjectQueue(input, plan, inventory.Day);
        var calendar = projection.Calendar;
        var reviewed = origin.View with
        {
            Tasks = calendar.Library.Count, Claims = calendar.Runs.Count,
            Next = Next(calendar, inventory.Day, TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime)),
            Details = "转换预览。原有定义和认领记录保留，旧队列使用手动时段。自动执行保持关闭。"
        };
        return new(Build, "map-review", Preview: QueueProof(inventory, origin, plan, projection), Sources: [reviewed]);
    }

    private static ApprovedQueue? ConfirmQueue(MigrationRequest request, Inventory current, Origin? selected)
    {
        if (selected?.View.NeedsMapping != true)
        {
            if (request.Queue != null || request.QueueProof != null) throw Changed();
            return null;
        }
        var origin = current.Sources.Single(s => s.View.Choice == selected.View.Choice);
        if (!origin.View.Selectable || !origin.View.NeedsMapping || origin.View.Pending != 0 ||
            !origin.NeedsUpgrade || origin.Digest != selected.Digest) throw Changed();
        var plan = request.Queue ?? throw Changed();
        var result = ProjectQueue(ReadQueue(origin.Path, current.Day), plan, current.Day);
        var proof = QueueProof(current, origin, plan, result);
        if (request.QueueProof != proof) throw Changed();
        return new(plan, result.Digest, proof);
    }
}
