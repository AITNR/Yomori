using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using Yomori.Transport;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed partial class MigrationStore
{
    private const string Config = "config.json", Calendar = "daily_orchestration.v2.json", Legacy = "daily_orchestration.json";
    private const string Hold = "recovery-hold.json", Lock = ".host.lock", Wizard = "init-wizard.json";
    private readonly string _app, _data, _workspaces, _launch, _key, _state;
    private readonly Func<IEnumerable<string>> _installed;
    private readonly Action<Guid> _checkStartup;
    private readonly bool _credentials;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _checkpoint;
    private string Binding => Path.Combine(_launch, _key, "default.id");
    private string Pending => Path.Combine(_state, "pending.bin");
    private string Owner => Path.Combine(_state, "owner.bin");
    private string Workspace(Guid id) => Path.Combine(_workspaces, id.ToString("N"));
    private static string Build => LocalPipe.Build;

    internal MigrationStore(string user, string app, Func<IEnumerable<string>> installations, Action<Guid> checkStartup,
        bool checkCredentials = false, TimeProvider? clock = null, Action<string>? checkpoint = null,
        string? syntheticHistoryRoot = null)
    {
        _app = Root(app);
        _data = Path.Combine(Root(user), "Yomori");
        _workspaces = Path.Combine(_data, "HostWorkspaces");
        _launch = Path.Combine(_data, "WorkspaceLaunch");
        _state = Path.Combine(_data, "HostMigration");
        _key = Hash(_app.ToUpperInvariant());
        _installed = installations;
        _checkStartup = checkStartup;
        _credentials = checkCredentials;
        _clock = clock ?? TimeProvider.System;
        _checkpoint = checkpoint;
        // The production setup process and the isolated test store use different roots.
        // A folder supplied by the setup client can never redirect the shared history root.
        _historyRoot = checkCredentials ? SharedHistoryRoot() : syntheticHistoryRoot;
        foreach (var dir in new[] { _data, _workspaces, _launch, _state, Path.GetDirectoryName(Binding)! })
            if (Exists(dir, true)) Owned(dir);
    }

    private static Guid? Bound(string path)
    {
        if (!Exists(path)) return null;
        using var input = Open(path);
        Span<byte> buffer = stackalloc byte[32];
        if (input.Length == buffer.Length)
        {
            input.ReadExactly(buffer);
            if (Guid.TryParseExact(Encoding.ASCII.GetString(buffer), "N", out var value) && value != Guid.Empty) return value;
        }
        throw new MigrationConflict("启动记录损坏。已保留原文件，请先核对备份。");
    }

    private sealed record Origin(string Path, Guid? Id, string Digest, MigrationSource View, bool Empty = false, bool NeedsUpgrade = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HistoryDigest = null)
    {
        // Rebuild from the pinned configuration on restart. No persisted list of paths is trusted.
        [JsonIgnore] public HistoryClaim[] Claims { get; init; } = [];
        [JsonIgnore] public bool Registered { get; init; }
    }
    private sealed record Inventory(Guid? BoundId, Origin[] Sources, string Preview, DateOnly Day)
    {
        internal string Other(Guid target) => Fingerprint(Sources.Where(s => !s.Empty && s.Id != target)
            .Select(s => new { s.View.Choice, s.Digest }).ToArray());
    }

    private static string Location(string path, bool installed)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            path = "%USERPROFILE%" + path[home.Length..];
        return (installed ? "安装版 · " : "原程序 · ") + path;
    }

    private static bool LegacyEvidence(string path, bool appRoot)
    {
        if (new[] { Config, Calendar, Legacy, Wizard, "config.broken.json" }.Any(f => Exists(Path.Combine(path, f)))) return true;
        if (ProxyInputs(path).Any()) return true;
        if (!appRoot) return false;
        foreach (var folder in new[] { "runtime_stats", "backups", "logs" })
        {
            var dir = Path.Combine(path, folder);
            if (!Exists(dir, true)) continue;
            if (folder != "logs" && Directory.EnumerateFileSystemEntries(dir).Any()) return true;
            if (Directory.EnumerateFiles(dir).Any(f => Path.GetFileName(f) is "runtime_history.json" or "last_abnormal_report.json" ||
                Path.GetFileName(f).StartsWith("session_", StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    private List<Origin> LegacySources(string? folder, DateOnly today)
    {
        var roots = new SortedDictionary<string, bool>(Same);
        var registered = new HashSet<string>(Same);
        foreach (var app in _installed().Select(Root).Append(_app).Distinct(Same))
        {
            registered.Add(app);
            DirectoryInfo? p = new(app);
            for (int i = 0; p != null && i < 8; i++, p = p.Parent)
            {
                bool config = Exists(Path.Combine(p.FullName, Config));
                bool assets = Exists(Path.Combine(p.FullName, "assets"), true);
                if ((i == 0 || config || assets) && LegacyEvidence(p.FullName, i == 0 || assets))
                    roots[p.FullName] = !Same.Equals(app, _app) || roots.GetValueOrDefault(p.FullName);
                if (config || assets) break;
            }
        }
        if (folder != null)
        {
            string manual = Root(folder);
            if (!Exists(Path.Combine(manual, Config)) || manual.StartsWith(_data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || Same.Equals(_data, manual) || Path.GetDirectoryName(manual) == null)
                throw new MigrationConflict("请选择原程序中含有配置文件的本地目录。");
            roots.TryAdd(manual, false);
        }
        var sources = new List<Origin>();
        foreach (var pair in roots)
        {
            Owned(pair.Key);
            sources.Add(Inspect(pair.Key, null, Location(pair.Key, pair.Value), today) with { Registered = registered.Contains(pair.Key) });
        }
        return sources;
    }

    private Inventory Discover(string? folder, DateOnly? fixedDay = null, Guid? exclude = null)
    {
        var today = fixedDay ?? DailyCalendar.Today(_clock.GetUtcNow(), _clock.LocalTimeZone);
        var bound = Bound(Binding);
        var sources = LegacySources(folder, today);
        var ids = new SortedSet<Guid>();
        if (Exists(_launch, true))
        {
            foreach (var directory in Directory.EnumerateDirectories(_launch))
            {
                Owned(directory);
                if (Bound(Path.Combine(directory, "default.id")) is Guid id) ids.Add(id);
            }
        }
        if (Exists(_workspaces, true))
        {
            foreach (var directory in Directory.EnumerateDirectories(_workspaces))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id) || id == Guid.Empty)
                    throw new MigrationConflict("发现无法识别的数据目录，请保留原件并核对目录结构。");
                Owned(directory);
                ids.Add(id);
            }
        }
        foreach (var id in ids.Where(id => id != exclude))
        {
            string path = Workspace(id);
            bool exists = Exists(path, true);
            string label = id == bound ? "本机数据 · 当前安装" : "本机数据 · 其他安装或已移动的副本";
            if (!exists || !Exists(Path.Combine(path, Config)) && !Files(path).Any())
            {
                var view = new MigrationSource(Hash(path.ToUpperInvariant()), label, exists ? Directory.GetLastWriteTimeUtc(path) : DateTimeOffset.MinValue,
                    [], 0, 0, 0, "无", "只有启动记录，未找到可用配置。请定位原程序目录。", false);
                sources.Add(new(path, id, exists ? "empty" : "missing", view, true));
                continue;
            }
            sources.Add(Inspect(path, id, label, today));
        }
        if (sources.Count > 128) throw new MigrationConflict("数据来源过多，请先整理旧副本。");
        var preview = Fingerprint(new { _key, bound, today, choices = sources.Select(s => new { s.View.Choice, s.Digest }) });
        return new(bound, sources.ToArray(), preview, today);
    }

    private static IEnumerable<string> Inputs(string root, bool host, bool includeProxy = true)
    {
        foreach (string file in new[] { Config, Calendar, Legacy, Wizard, "host-settings.json", "agent-target.json", "agent-targets.json", Hold })
            if (Exists(Path.Combine(root, file))) yield return Path.Combine(root, file);
        if (includeProxy)
            foreach (var path in ProxyInputs(root)) yield return path;
        foreach (var dir in new[] { "backups", "runtime_stats", "operations", "legacy-history" })
            if (host || dir is "backups" or "runtime_stats")
                foreach (var path in Files(Path.Combine(root, dir))) yield return path;
    }

    private static string Digest(string root, bool host, bool ignoreHold = false, bool includeProxy = true) => Fingerprint(Inputs(root, host, includeProxy)
        .Where(p => !ignoreHold || !Same.Equals(p, Path.Combine(root, Hold)))
        .Select(p => new { Name = Path.GetRelativePath(root, p), Stamp = Stamp(p) }));

    private static void RejectSecrets(JsonNode? value)
    {
        if (value is JsonArray list) foreach (var item in list) RejectSecrets(item);
        if (value is not JsonObject data) return;
        foreach (var (key, item) in data)
        {
            string name = key.Replace("_", "").Replace("-", "").ToLowerInvariant();
            if (item is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.Length > 0 &&
                (name.Contains("password") || name.EndsWith("secret") || name.EndsWith("token") ||
                 name.EndsWith("apikey") || name.EndsWith("cdk") || name == "authorization" ||
                 name == "updateproxyurl" && Uri.TryCreate(text, UriKind.Absolute, out var address) && address.UserInfo.Length > 0))
                throw new MigrationConflict("原配置包含需单独保管的凭据。请先在原程序中移除明文凭据，迁移后重新授权。");
            RejectSecrets(item);
        }
    }

    private static string Mask(string text)
    {
        var name = new string(text.Where(char.IsLetterOrDigit).Take(12).ToArray());
        return name.Length < 2 ? "未命名通道" : name.Length == 2 ? name[..1] + "＊" : name[..1] + "＊" + name[^1];
    }

    private string Channel(RdpChannel channel, Guid? id)
    {
        string label = Mask(channel.Name);
        if (!_credentials) return label;
        if (id == null) return label + "（迁移后重新确认）";
        var status = RdpCredentialStore.WorkspaceStatus(id.Value, channel.Host, channel.User);
        return label + (status switch
        {
            CredentialReadStatus.Found => "（已保存）",
            CredentialReadStatus.Missing => "（缺失）",
            _ => "（无法读取）"
        });
    }

    private static string Next(CalendarDocument calendar, DateOnly day, TimeOnly time)
    {
        var dates = Enumerable.Range(0, 15).Select(day.AddDays).Concat(calendar.Days.Keys.Select(key =>
            DateOnly.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture))).Where(d => d >= day).Distinct().Order();
        foreach (var date in dates)
        foreach (var slot in calendar.Resolve(date).OrderBy(s => s.Time, StringComparer.Ordinal))
        {
            if (slot.Time == null || !TimeOnly.TryParseExact(slot.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                || date == day && at <= time) continue;
            if (slot.Queues.Any(q => q.Enabled && q.Entries.Any(e => e.Enabled) && !calendar.Runs.Any(r =>
                (r.SlotId == slot.Id && r.ChannelId == q.ChannelId || r.SlotId == "*" && r.ChannelId == "*") && r.Day == DailyCalendar.Key(date))))
                return $"{DailyCalendar.Key(date)} {slot.Time}";
        }
        return "无已排定时刻";
    }

    private Origin Inspect(string root, Guid? id, string label, DateOnly day)
    {
        string file = Path.Combine(root, Config);
        if (!Exists(file)) throw new MigrationConflict("发现旧日历、历史或备份，但缺少配置。请先找回同批配置。");
        var digest = InspectDigest(root, id.HasValue, out bool proxyRestricted, out bool proxyReadable);
        var source = LegacyQueueSource.Capture(file);
        var raw = source.ParseObject();
        if (raw.Count == 0 || (id == null && !raw.Any(p => p.Key.ToLowerInvariant() is "rdp" or "tasks" or "theme" or
            "local_execution_enabled" or "window" or "auto_start_tasks" or "update_channel" or "skydive")))
            throw new MigrationConflict("无法识别旧配置。请核对程序目录，未创建新数据。");
        if (id == null) RejectSecrets(raw);
        var configuration = ConfigManager.ProjectHistoricalQueue(raw);
        var channels = configuration.Rdp.Channels;
        if (channels.Any(c => string.IsNullOrWhiteSpace(c.Id)) || channels.Select(c => c.Id).Distinct(Same).Count() != channels.Count)
            throw new MigrationConflict("通道标识缺失或重复。请先在原程序中核对通道。");
        string v2 = Path.Combine(root, Calendar);
        var calendar = new CalendarStore(v2).Read();
        if (Exists(v2))
        {
            var document = LegacyQueueSource.Capture(v2).ParseObject();
            if (document["SchemaVersion"]?.GetValue<int>() != 2 || calendar.Library.Select(t => t.Id).Distinct(Same).Count() != calendar.Library.Count ||
                document["Library"] is JsonArray rows && rows.Any(row => string.IsNullOrWhiteSpace(row?["Id"]?.ToString())) ||
                document["Runs"] is JsonArray runs && runs.Any(run => string.IsNullOrWhiteSpace(run?["Token"]?.ToString())))
                throw new MigrationConflict("日历版本、任务身份或认领记录不完整。请核对原件。");
        }
        bool removal = ChannelRemovalFiles.Pending(file);
        var queueJournal = Path.Combine(root, "backups", "calendar-import", "queue-retirement.json");
        string? phase = Exists(queueJournal) ? LegacyQueueSource.Capture(queueJournal).ParseObject()["Stage"]?.ToString() : null;
        bool legacy = LegacyQueueRetirement.HasLegacy(raw) || phase == null && Exists(Path.Combine(root, Legacy));
        bool recovery = removal || phase != null && phase != "complete";
        bool mapping = false;
        string? blocked = null;
        // A prior legacy startup can already have captured the untouched files. Never
        // offer replacement choices for a saved mapping or a partially written V2.
        bool untouched = !removal && phase == "captured" && UnmappedCapture(root, source, queueJournal);
        if (legacy && (!recovery || untouched))
        {
            var invalid = LegacyQueueSource.ValidateQueue(raw).Count != 0;
            var scopes = new[] { new CalendarImportScope(TaskScopePlanner.LocalScopeId, configuration.LocalExecutionEnabled) }
                .Concat(channels.Select(ch => new CalendarImportScope(ch.Id, ch.Enabled)));
            var daily = new DailyPlanStore(Path.Combine(root, Legacy)).Read();
            var preview = CalendarImport.Preview(calendar, configuration.Tasks, daily, scopes, true, day, retireLegacyQueues: true);
            if (invalid || !preview.CanRetire || preview.RuleDifferences)
            {
                if (!preview.OtherConflict && !preview.RuleShapeConflict &&
                    (preview.IdentityConflict || preview.RuleDifferences) &&
                    CanMapQueue(source, raw, calendar, daily, configuration, invalid)) mapping = true;
                else blocked = "旧队列、规则或认领记录无法无损转换，已保留原件。请核对同一批备份";
            }
            else calendar = preview.Document;
        }
        if (Exists(Path.Combine(root, "host-settings.json")) &&
            LegacyQueueSource.Capture(Path.Combine(root, "host-settings.json")).ParseObject()["Revision"]?.GetValue<long>() is not >= 0)
            throw new InvalidDataException();
        if (Exists(Path.Combine(root, Wizard)) && LegacyQueueSource.Capture(Path.Combine(root, Wizard)).ParseObject()["version"]?.GetValue<int>() != InitWizardState.CurrentVersion)
            throw new MigrationConflict("引导记录版本无法识别，已保留原件。");
        int pending = calendar.Runs.Count(r => r.Status is "claimed" or "pending" or "running" or "uncertain");
        if (id.HasValue)
        {
            foreach (var path in Files(Path.Combine(root, "operations")).Where(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                var op = LegacyQueueSource.Capture(path).ParseObject();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var opId) ||
                    !Guid.TryParse(op["Intent"]?["Operation"]?.ToString(), out var actual) || opId != actual) throw new InvalidDataException();
                if (op["State"]?.ToString() is "pending" or "running" or "uncertain" or "transferring" or "desktop-open") pending++;
            }
        }
        var details = new List<string>();
        if (id != null && Exists(Path.Combine(root, "legacy-history"), true))
            details.Add($"已保留 {HostMigrationHistory.Batches(root).Count()} 批旧统计，原累计统计独立存档");
        if (recovery) details.Add("须先在副本中恢复上次变更并复核");
        bool upgrade = legacy || recovery;
        bool inPlace = id.HasValue && !upgrade;
        if (!proxyReadable) details.Add("代理恢复记录无法读取，请检查文件占用和权限后从原后台核对");
        else if (proxyRestricted) details.Add(inPlace ? "将原位接回，请在设置中核对上次代理更改" : ProxyReview);
        if (pending > 0) details.Add("请先在原程序中核对未决运行");
        if (Exists(Path.Combine(root, Hold))) details.Add("后台处于维护状态");
        if (blocked != null) details.Add(blocked);
        else if (mapping) details.Add("需逐行核对旧脚本与已有任务定义。当前显示转换前的日历");
        else if (legacy) details.Add("旧队列将与日历一同核对");
        if (calendar.CalendarMode || configuration.AutoStartTasks) details.Add("原自动执行授权不会转移");
        if (id == null && calendar.Library.Any(t => !string.IsNullOrWhiteSpace(t.Task.ScriptPath))) details.Add("脚本保留原路径，运行前需重新核对");
        var stamp = Inputs(root, id.HasValue, includeProxy: proxyReadable).Max(File.GetLastWriteTimeUtc);
        var view = new MigrationSource(Hash(root.ToUpperInvariant()), label, stamp, channels.Select(c => Channel(c, id)).ToArray(),
            calendar.Library.Count, calendar.Runs.Count, pending, Next(calendar, day, TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime)),
            string.Join("。", details), blocked == null && pending == 0 && proxyReadable && (!proxyRestricted || inPlace), mapping);
        if (digest != InspectDigest(root, id.HasValue, out bool stillRestricted, out _) || proxyRestricted != stillRestricted) throw Changed();
        return new(root, id, digest, view, NeedsUpgrade: upgrade)
        {
            Claims = id == null ? HistoryClaims(configuration.Rdp, raw) : []
        };
    }

    private static MigrationConflict Changed() => new("预览后数据发生变化，请重新核对来源。未覆盖原件。");
}
