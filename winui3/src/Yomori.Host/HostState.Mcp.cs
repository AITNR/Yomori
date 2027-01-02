using Yomori.Domain.Skydive;
using System.Globalization;
using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Host;

internal sealed partial class HostState
{
    internal bool SkyConfigured => _allowGraphics && _config.ExternalSky && _agent != null;
    internal static object[] McpTools(bool write, bool sky, bool input)
    {
        object Tool(string name, string description, object properties, bool readOnly, params string[] required) => new
        {
            name, description, inputSchema = new { type = "object", properties, required, additionalProperties = false },
            annotations = new { readOnlyHint = readOnly, destructiveHint = !readOnly, openWorldHint = false }
        };
        var id = new { type = "string", maxLength = 64 };
        var batch = new { type = "string", pattern = "^[0-9a-f]{32}$" };
        var limit = new { type = "integer", minimum = 1, maximum = 50 };
        var cursor = new { type = "string", pattern = "^[0-9]{1,9}$" };
        var actions = new List<string> { "list", "preview" };
        if (write) actions.AddRange(["preflight", "enable", "disable", "start", "stop"]);
        var fields = new Dictionary<string, object>
        {
            ["action"] = new { @enum = actions }, ["day"] = new { type = "string", format = "date" },
            ["rule"] = new { @enum = new[] { "date", "weekly", "daily" } },
            ["slot_id"] = new { type = "string", maxLength = 128 }, ["channel_id"] = id,
            ["limit"] = limit, ["cursor"] = cursor
        };
        if (write)
        {
            fields["batch_id"] = fields["request_id"] = batch;
            fields["expected_revision"] = new { type = "integer", minimum = 0 };
            fields["expected_profile"] = new { type = "string", pattern = "^[0-9A-F]{64}$" };
            fields["all_channels"] = new { type = "boolean" };
        }
        object[] tools = [Tool("yomori_status", "按批次与通道查询工作区运行记录，空通道 ID 对应本机。view=stats 需要 batch_id，分页查询脚本耗时和结果，不含任务名称或原始日志。",
            new { channel = id, batch_id = batch, limit, cursor, view = new { @enum = new[] { "runs", "stats" } } }, true),
            Tool("yomori_tasks", "按 day 与 rule 查看安排，preview 指定 slot_id。" + (write ?
            "preflight 对今天的 date 规则逐通道只读预检，需提供时段和预览的版本。启停队列需明确规则、通道、时段和请求 ID，并将预览的 revision 和 profile_version 原样传入 expected_revision 和 expected_profile。启动还需指定今天及 channel_id 或 all_channels。含断开或注销收尾的队列请在受信任前端启动。stop 指定 batch_id 和通道范围，只确认停止受理。" : ""),
            fields, !write, "action"),
            Tool("yomori_config", "仅支持 get。calendar 返回工作区日历版本、开关和规则数量。task_library 按 task_id 查询或分页列出任务编号、归档状态和版本，不含名称、路径、参数与凭据。翻页请传入上一页的 revision 作为 expected_revision，过期后从首页重读。",
                new { action = new { @enum = new[] { "get" } }, section = new { @enum = new[] { "calendar", "task_library" } },
                    task_id = new { type = "string", minLength = 1, maxLength = 160 }, limit, cursor,
                    expected_revision = new { type = "integer", minimum = 0 } }, true, "action", "section"),
            Tool("yomori_scripts", "分页读取工作区脚本目录或当前传输状态。",
                new { action = new { @enum = new[] { "catalog", "inspect" } }, projectId = id, limit, cursor }, true, "action")];
        if (write)
        {
            var stopFields = new Dictionary<string, object>
            {
                ["batch_id"] = batch, ["stop_queue"] = new { type = "boolean" },
                ["channel"] = id, ["all_channels"] = new { type = "boolean" }
            };
            var stopHelp = "停止指定批次需同时提供 stop_queue=true、batch_id 以及 channel 或 all_channels=true。空字符串通道表示本机。仅确认受理，终态用 yomori_status 核对。不会停止本机人工输入。";
            if (sky)
            {
                stopFields["review"] = batch;
                stopHelp += "仅撤回原客户端的委派时只传 review。releasing 表示仍在等待释放。两种请求不能混用。";
            }
            tools = [.. tools, Tool("yomori_stop", stopHelp, stopFields, false)];
        }
        if (!sky) return tools;
        if (write) tools = [.. tools, Tool("yomori_connect", "request 用新 request、channel 通道编号、mode 和 disconnect 布尔值申请连接或断开。需要 X-Yomori-Skydive-Client。请在工作区选择同一通道和显示方式，点击核对外部连接并在 60 秒内核对完整确认码。用 review 查询 status 或 cancel。受理不代表已登录或已断开。",
            new { action = new { @enum = new[] { "request", "status", "cancel" } }, channel = id,
                mode = new { @enum = new[] { "mstscax", "mstscax_capture", "embedded", "direct_gpu" } },
                disconnect = new { type = "boolean" }, request = batch, review = batch }, false, "action")];
        var verbs = new List<string> { "targets", "observe", "poll", "cancel", "status", "start", "progress", "pause", "resume", "stop", "handoff", "result" };
        var scopes = new List<string> { "foreground_metadata", "foreground_preview" };
        var skyFields = new Dictionary<string, object>
        {
            ["action"] = new { @enum = verbs }, ["scope"] = new { @enum = scopes },
            ["review"] = batch, ["request"] = batch
        };
        var description = "targets 申请一次，observe 申请限时核对同一目标（最多五次，间隔至少一秒，wait 时稍后再查）。30 秒内用同一客户端请求头和 review 确认码执行 poll 查询或 cancel 撤回，在本机直传窗口检查目标并核对确认码。默认仅返回程序名和尺寸。仅当 start 指定 scope=foreground_preview 且本机单独同意，poll 返回一张当前窗口的 PNG 缩略图并结束，不授予输入权限。status 查询可用性。start 需指定 scope 和唯一 request，核对程序名和尺寸使用 foreground_metadata，返回 review。使用 review 调用 progress、pause、resume、poll、stop、handoff 或 result。交还后需本地另行开启人工输入。";
        if (write && input)
        {
            verbs.Add("execute");
            scopes.AddRange(["foreground_navigation", "foreground_sequence"]);
            var direction = new { @enum = new[] { "up", "down", "left", "right" } };
            skyFields["key"] = direction;
            skyFields["keys"] = new { type = "array", items = direction, minItems = 2, maxItems = 5 };
            skyFields["step"] = batch;
            description += "方向键申请期间每 10 秒用原客户端查询 progress 或 result，15 秒失联自动结束，总时限仍为 30 秒。写入和输入均启用时可用 foreground_navigation 及 key 单独申请一次方向键，本机确认后使用 execute 和 review 投递。foreground_sequence 使用 keys 申请固定的 2 至 5 个方向，本机确认完整顺序后，每步 execute 都要带 review 和最新 step，暂停恢复后重新查询 progress。每步确认释放后才能继续，超时、失焦或交还即结束。状态未知不得重试。";
        }
        if (write)
        {
            verbs.Add("instruct");
            scopes.AddRange(["window", "desktop"]);
            skyFields["target"] = skyFields["operation"] = batch;
            skyFields["channel"] = new { type = "string", maxLength = 64 };
            skyFields["strategy"] = new { @enum = WorkspaceDelegation.Strategies(input) };
            skyFields["text"] = new { type = "string", maxLength = 800 };
            description += "本机开启等待委派后，targets 返回短期窗口或桌面票据。用票据中的 channel、target、scope（window 或 desktop）及 strategy、text、唯一 request 调用 start。";
            description += input
                ? "auto 由本机选择模式，absolute 仅申请绝对坐标控制，relative 仅申请相对移动控制。本机可改为仅观察或拒绝，申请本身不授予输入权限。"
                : "仅支持 auto，用户确认后只能观察。";
            description += "外部委派不能使用麦克风。每 10 秒内用 operation 查 progress，instruct 需新 request 和最多 256 字的 text。暂停会停止共享，继续需重新核对。";
        }
        const string approval = "必须带原 X-Yomori-Skydive-Client 请求头。使用独立 request 申请，在本机直传窗口核对确认码并允许。后续调用传 review，离开前台或 30 秒到期即停止。";
        var inspect = new { action = new { @enum = new[] { "start", "poll", "progress", "stop", "result" } }, request = batch, review = batch };
        tools = [.. tools, Tool("yomori_skydive", description, skyFields, false, "action"),
            Tool("yomori_window", "start 后用 poll 核对前台程序和尺寸，最多五次，间隔至少一秒。不会激活、关闭或操作窗口。" + approval, inspect, false, "action"),
            Tool("yomori_screenshot", "start 后用 poll 取一张单独同意的前台窗口 PNG 缩略图。不会提供整屏或自动回退。" + approval, inspect, false, "action"),
            Tool("yomori_frames", "open 申请最多五张前台窗口 PNG 缩略图，间隔至少一秒。用 progress 获取本次 step，acquire 传 review 和 step，每次成功后重新查询。close 结束。连续共享默认关闭，须在本机设置开启指定窗口连续视频流，每次单独 pipe_open，传 request 和同账户同会话读者 client_pid，返回 stream 供本机核对。原客户端用 pipe_status 和 stream 领取 window_pipe_v1 连接参数，5 秒内完成握手。前台窗口只读 D3D11 双槽，从申请起最多 30 秒，pipe_close 携 stream 撤回。不得记录连接密钥。" + approval,
                new { action = new { @enum = new[] { "open", "progress", "acquire", "close", "result", "pipe_open", "pipe_status", "pipe_close" } }, request = batch, review = batch, step = batch, stream = batch, client_pid = new { type = "integer", minimum = 1 } }, false, "action")];
        if (!write || !input) return tools;
        var pixel = new { type = "integer", minimum = 0, maximum = 8191 };
        var size = new { type = "integer", minimum = 1, maximum = 8192 };
        return [.. tools, Tool("yomori_input", "start 可用 x、y、width、height 申请一次鼠标操作。gesture 默认 click，另支持 right_click、middle_click、move、scroll_up、scroll_down 和 drag。滚轮固定一格，左键直线拖动须提供 end_x、end_y。使用原窗口客户区像素和实际宽高，左上角为 (0,0)，不能使用缩略图坐标或与按键混用。也可用 key 单独申请一次按键或组合键（使用枚举中的完整小写值，如 ctrl+shift+left，所有按键同时按下并逆序释放），或 keys 申请 2 至 5 步固定方向键顺序。确认后按步 execute，连续操作须带 progress 返回的最新 step。每 10 秒查询 progress，失联 15 秒撤回。未知结果不要重发。" + approval,
            new { action = new { @enum = new[] { "start", "progress", "execute", "pause", "resume", "stop", "handoff", "result" } },
                request = batch, review = batch, step = batch, key = new { @enum = ReviewedKey.Names }, keys = skyFields["keys"],
                gesture = new { @enum = ReviewedPointer.Gestures }, x = pixel, y = pixel, width = size, height = size, end_x = pixel, end_y = pixel }, false, "action")];
    }

    internal async Task<(object Result, bool Failed)> McpAsync(string tool, JsonElement args, bool write, CancellationToken ct, Guid caller = default)
    {
        void Only(params string[] allowed)
        {
            if (args.EnumerateObject().Any(p => !allowed.Contains(p.Name))) throw new ArgumentException();
        }
        string? Field(string name, int max = 64)
        {
            if (!args.TryGetProperty(name, out var value)) return null;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not string s || s.Length > max || s.Any(char.IsControl))
                throw new ArgumentException();
            return s;
        }
        long Number(string name, long fallback) => !args.TryGetProperty(name, out var value) ? fallback :
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long result) && result >= 0 ? result : throw new ArgumentException();
        Guid Id(string name) => Guid.TryParseExact(Field(name), "N", out var id) && id != Guid.Empty && id.ToString("N") == Field(name)
            ? id : throw new ArgumentException();
        bool Has(string name) => args.TryGetProperty(name, out _);
        var cursor = Field("cursor", 9) ?? "0";
        if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out int offset) || Number("limit", 50) is < 1 or > 50)
            throw new ArgumentException();
        int limit = (int)Number("limit", 50);
        object Page<T>(IEnumerable<T> source)
        {
            var page = source.Skip(offset).Take(limit + 1).ToArray();
            return new { items = page.Take(limit).ToArray(), next_cursor = page.Length > limit ? (offset + limit).ToString(CultureInfo.InvariantCulture) : null };
        }
        static object? Run(RunInfo? run, string? channel) => run == null ? null : new
        {
            batch_id = run.Batch, slot_id = run.Slot, state = run.State, started = run.Started, finished = run.Finished,
            channels = run.Channels?.Where(c => channel == null || c.Channel == channel).Select(c => new
                { channel_id = c.Channel, state = c.State, exit_code = c.ExitCode, finished = c.Finished }).ToArray()
        };
        static (object, bool) Fail(string error) => (new { error }, true);
        (object, bool) StopBatch(string batch, string? selected)
        {
            if (!_owner.Stop(batch, selected)) return Fail("stale");
            Changed("stop-requested", batch);
            return (new { batch_id = batch, stop_requested = true }, false);
        }
        await _gate.WaitAsync(ct);
        try
        {
            if (ShuttingDown) return Fail("closing");
            // A request may have authenticated or waited for this gate before revocation.
            if (McpMode == "off") return Fail("revoked");
            write = write && McpMode == "write";
            if (tool == "yomori_connect" && write) return ConnectionCall(caller, args);
            if (tool == "yomori_status")
            {
                Only("channel", "batch_id", "limit", "cursor", "view");
                var selected = Field("channel");
                string? batch = Has("batch_id") ? Id("batch_id").ToString("N") : null;
                var runs = Runs.Where(r => (batch == null || r.Batch == batch) &&
                    (selected == null || r.Channels?.Any(c => c.Channel == selected) == true));
                var view = Field("view") ?? "runs";
                if (view == "stats")
                {
                    if (batch == null) throw new ArgumentException();
                    if (!runs.Any()) return Fail("unknown");
                    var rows = _activity.ReadStats(batch).Where(row => selected == null || row.Channel == selected)
                        .Select(row => new { channel_id = row.Channel, index = row.Index, state = row.State,
                            duration_ms = row.DurationMs, exit_code = row.ExitCode });
                    return (new { batch_id = batch, stats = Page(rows) }, false);
                }
                if (view != "runs") throw new ArgumentException();
                return (new { epoch = Epoch, sequence = _sequence, maintenance = _maintenance, blocked = _blocked,
                    runs = Page(runs.Select(r => Run(r, selected))) }, false);
            }
            var action = Field("action");
            if (tool == "yomori_config")
            {
                if (action != "get") throw new ArgumentException();
                var section = Field("section");
                if (section == "calendar")
                {
                    Only("action", "section");
                    var calendar = _calendar.Read();
                    return (new { section, revision = calendar.Revision, calendar_mode = calendar.CalendarMode,
                        counts = new { library = calendar.Library.Count, archived = calendar.Library.Count(t => t.Archived),
                            daily_slots = calendar.Daily.Count, week_rules = calendar.Week.Count, day_rules = calendar.Days.Count } }, false);
                }
                Only("action", "section", "task_id", "cursor", "limit", "expected_revision");
                var taskId = Field("task_id", 160);
                if (section != "task_library" || taskId != null && (string.IsNullOrWhiteSpace(taskId) || Has("cursor") || Has("limit")) ||
                    offset != 0 && !Has("expected_revision")) throw new ArgumentException();
                var library = _calendar.Read();
                if (Number("expected_revision", library.Revision) != library.Revision) return Fail("stale");
                var rows = library.Library.Select(t => new { id = t.Id, archived = t.Archived, version = t.Version });
                if (taskId == null) return (new { section, revision = library.Revision, tasks = Page(rows) }, false);
                var item = rows.SingleOrDefault(t => t.id == taskId);
                if (item == null) return Fail("unknown");
                return (new { section, revision = library.Revision, task_id = taskId, item }, false);
            }
            if (tool == "yomori_scripts")
            {
                if (action == "inspect")
                {
                    Only("action");
                    var transfer = _packages.View;
                    return (new { projectId = transfer?.Project, phase = transfer?.Phase, percent = transfer?.Percent }, false);
                }
                Only("action", "projectId", "limit", "cursor");
                if (action != "catalog") throw new ArgumentException();
                var project = Field("projectId");
                return (Page(WorkspacePackages.Catalog(null).Where(p => project == null || p.Id == project)
                    .Select(p => new { projectId = p.Id, name = p.Name, game = p.Game, download = p.Download, mirror = p.Mirror })), false);
            }
            if (tool == "yomori_stop" && write)
            {
                Only("batch_id", "channel", "all_channels", "stop_queue");
                if (!args.TryGetProperty("stop_queue", out var stop) || stop.ValueKind != JsonValueKind.True ||
                    Has("channel") == Has("all_channels") || Has("all_channels") && args.GetProperty("all_channels").ValueKind != JsonValueKind.True)
                    throw new ArgumentException();
                return StopBatch(Id("batch_id").ToString("N"), Field("channel"));
            }
            if (tool != "yomori_tasks") throw new ArgumentException();
            var channel = Field("channel_id");
            var slot = Field("slot_id", 128);
            if (action is "start" or "stop")
            {
                if (args.TryGetProperty("all_channels", out var all) && all.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ArgumentException();
                if ((channel == null) != (all.ValueKind == JsonValueKind.True)) throw new ArgumentException();
            }
            if (action == "stop" && write)
            {
                Only("action", "batch_id", "all_channels", "channel_id");
                return StopBatch(Id("batch_id").ToString("N"), channel);
            }
            if (!DateOnly.TryParseExact(Field("day"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new ArgumentException();
            var rule = Field("rule");
            var scope = rule switch
            {
                "date" => CalendarExecutionScope.Date, "daily" => CalendarExecutionScope.Daily,
                "weekly" => CalendarExecutionScope.Weekly, _ => throw new ArgumentException()
            };
            if (action is "list" or "preview")
            {
                Only("action", "day", "rule", "slot_id", "channel_id", "limit", "cursor");
                if (action == "preview" && string.IsNullOrWhiteSpace(slot)) throw new ArgumentException();
                var doc = _calendar.Read();
                var slots = doc.ResolveForExecution(day, scope).Where(s => slot == null || s.Id == slot)
                    .SelectMany(s => s.Queues.Where(q => channel == null || q.ChannelId == channel).Select(q => new
                    {
                        slot_id = s.Id, time = s.Time, channel_id = q.ChannelId, enabled = q.Enabled, finish = q.Finish,
                        steps = q.Entries.Select(e => new { task_id = e.TaskId, enabled = e.Enabled, wait_seconds = e.WaitSeconds, wait_timing = e.WaitTiming }).ToArray()
                    }));
                var resolved = rule == "date" && doc.Days.ContainsKey(Field("day")!) ? "date" :
                    rule != "daily" && doc.Week.ContainsKey(((int)day.DayOfWeek + 6) % 7) ? "weekly" : "daily";
                return (new { revision = doc.Revision, profile_version = write ? _config.Version : null, resolved_rule = resolved, automatic = doc.CalendarMode, queues = Page(slots) }, false);
            }
            if (action == "preflight" && write)
            {
                Only("action", "day", "rule", "slot_id", "channel_id", "expected_revision", "expected_profile", "limit", "cursor");
                if (rule != "date" || string.IsNullOrWhiteSpace(slot)) throw new ArgumentException();
                var check = Preflight(Guid.NewGuid(), new Command("preflight", Revision: Number("expected_revision", -1),
                    Target: slot, Channel: channel, Scope: Field("day"), Version: Field("expected_profile")));
                if (check.Error is { } problem) return Fail(problem.Code);
                return (Page(check.Checks!.Select(row => new { channel_id = row.Channel, steps = row.Steps, ready = row.Problem == null && row.AgentWaitSeconds == 0, wait_for_agent_seconds = row.AgentWaitSeconds })), false);
            }
            if (!write || action is not ("start" or "disable" or "enable") || string.IsNullOrWhiteSpace(slot)) throw new ArgumentException();
            Only("action", "day", "rule", "channel_id", "all_channels", "slot_id", "request_id", "expected_revision", "expected_profile");
            var profile = Field("expected_profile");
            if (profile is not { Length: 64 } || !profile.All(char.IsAsciiHexDigitUpper)) throw new ArgumentException();
            long revision = Number("expected_revision", -1);
            if (revision < 0 || (action != "start" && (channel == null || Has("all_channels")))) throw new ArgumentException();
            var key = rule switch { "daily" => "daily", "weekly" => "week-" + (((int)day.DayOfWeek + 6) % 7), _ => Field("day") };
            var operation = Id("request_id");
            // A workspace approval to end a session does not grant the HTTP client that permission.
            // Replays must still reach the original durable result even after subsequent edits.
            if (action == "start" && !_entries.ContainsKey(operation) && revision == _calendar.Revision && profile == _config.Version &&
                _calendar.Read().ResolveForExecution(day, scope).Where(s => s.Id == slot).SelectMany(s => s.Queues)
                    .Any(q => q.Enabled && (channel == null || q.ChannelId == channel) && q.Finish != SessionFinishModes.Keep))
                return Fail("session-finish-denied");
            var command = action == "start"
                ? new Command("start", operation, revision, slot, Name: rule, Channel: channel, Scope: Field("day"), Version: profile)
                : new Command("toggle-queue", operation, revision, slot, Channel: channel, Scope: key, Enabled: action == "enable", Version: profile);
            var reply = Write(Guid.NewGuid(), command, false);
            if (reply.Error is { } fault) return (new { error = fault.Code, uncertain = fault.MayHaveApplied, revision = reply.Revision }, true);
            return (new { revision = reply.Revision, run = Run(reply.Run, channel) }, false);
        }
        finally { _gate.Release(); }
    }
}
