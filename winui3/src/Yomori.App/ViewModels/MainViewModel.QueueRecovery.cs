using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Journal = Yomori.Services.ConditionalQueueJournal;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record RecoveryTarget(string Channel, string User, string Identity, AgentSessionServer Server,
        string Generation, int Session);
    private sealed record RecoveryTicket(string Secret, string Revision, string Evidence, string Outcome, string Reason,
        long Until, string Review);
    private RecoveryTicket? _recoveryTicket;
    private bool _resolvingQueue;

    private static string RecoveryIdentity(RdpChannel channel) => Journal.Digest(new { channel.Id, channel.User, channel.Host });
    private static string[] RecoveryScripts(IEnumerable<TaskConfig> tasks) => tasks.Where(t => t.IsScriptTask)
        .SelectMany(t => new[] { t.ScriptPath, t.WaitProcessName, t.LauncherProcess, t.MainProcess })
        .Where(s => !string.IsNullOrWhiteSpace(s)).SelectMany(s => s.Split(new[] { ';', ',', '|', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        .Select(s => Path.GetFileName(s.Trim().Trim('"'))).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static QueueBinding? FreezeRecovery(QueuePlan plan)
    {
        if (plan.Frozen is null || plan.Generation is null || plan.Gateway is null) return null;
        var launch = plan.Frozen.ToLaunch[0];
        return new(launch.Channel.Id, RecoveryIdentity(launch.Channel), plan.Generation, RecoveryScripts(launch.Tasks),
            plan.Gateway.Server.CurrentWindowsSession(plan.Generation));
    }

    private bool RecoveryIdle() => SingleInstance.IsOwner && _boundQueues is null && !IsRunning && !IsRdpBusy
        && _pendingScriptStarts == 0 && !ScriptTransferGate.BlocksStart;

    private static string[] DispatchTargets(string command)
    {
        if (!Directory.Exists(AppPaths.LogDir)) return [];
        var marker = $"已下发远程执行指令 {command}，共 ";
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(AppPaths.LogDir, "*.log"))
        {
            var prepared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sent = false;
            var accepted = false;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains(command, StringComparison.Ordinal)) continue;
                sent |= line.Contains($"] [diag-v1] master_sent {command} 0 ", StringComparison.Ordinal);
                accepted |= line.Contains($"] [diag-v1] master_ack {command} 0 1 ", StringComparison.Ordinal);
                if (line.EndsWith($" 准备执行指令 {command}。", StringComparison.Ordinal)
                    && line.Length > 15 && line.AsSpan(10).StartsWith(" [通道：", StringComparison.Ordinal)
                    && line.IndexOf("] 批次 ", StringComparison.Ordinal) is var end && end > 15)
                    prepared.Add(line[15..end]);
                if (!line.Contains(marker, StringComparison.Ordinal) || !line.Contains("[通道：", StringComparison.Ordinal)) continue;
                var pos = line.LastIndexOf("，目标：", StringComparison.Ordinal);
                if (pos >= 0) result.Add(line[(pos + 4)..].TrimEnd('。'));
            }
            if (sent && accepted) tags.UnionWith(prepared);
        }
        return result.Count > 0 ? result.ToArray() : tags.Select(name => "tag:" + name).ToArray();
    }

    private RecoveryTarget[] RecoveryTargets(QueueOperation row, string[] history, List<string> blockers,
        out string[] scripts, out string channelId)
    {
        var channels = Config.Rdp.Channels.Where(c => RdpTargets.IsLocal(c.Host) && c.IsConfigured).ToArray();
        var tasks = new List<TaskConfig>();
        foreach (var item in row.TaskReceipts ?? [])
        {
            var matches = Tasks.Where(t => t.IsScriptTask && t.McpTaskId == item.task_id).ToArray();
            if (matches is [var task] && (item.project_id is null || item.project_id == task.ScriptProjectId)) tasks.Add(task);
            else if (row.Binding is null) blockers.Add("legacy_task_unverified");
        }
        scripts = row.Binding?.Scripts ?? RecoveryScripts(tasks);
        using var controller = System.Diagnostics.Process.GetCurrentProcess();
        var self = controller.SessionId;
        var ids = tasks.Select(t => t.ChannelId).Distinct().ToArray();
        var id = row.Binding?.Channel ?? (ids.Length == 1 ? ids[0] : "");
        channelId = id;
        var reserved = row.CommandId is null && !row.Sent && !row.Running;
        if (!reserved && (!Journal.Token(row.CommandId) || scripts.Length == 0)) blockers.Add("script_identity_unknown");
        var sessions = RdpSessionService.EnumerateSessions(out var complete);
        var secondary = sessions.Where(s => s.Id > 0 && s.Id != self && s.UserName.Length > 0).ToArray();
        if (!complete) blockers.Add("sessions_incomplete");
        if (secondary.Any(s => string.Equals(s.UserName, Environment.UserName, StringComparison.OrdinalIgnoreCase)))
            blockers.Add("controller_owner_ambiguous");
        var all = row.Binding is null && history.Length == 0;
        if (row.Binding is null && !reserved && ids.Length != 1) blockers.Add("legacy_binding_unknown");
        if (history.Length > 1) blockers.Add("conflicting_dispatch_history");
        if (id.Length > 0 && channels.Count(c => c.Id == id) != 1) blockers.Add("target_missing");
        var result = new List<RecoveryTarget>();
        foreach (var channel in channels.Where(c => all || c.Id == id))
        {
            var user = channel.User.Split('\\').Last();
            var accounts = secondary.Where(s => string.Equals(s.UserName, user, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (all && accounts.Length == 0 && channel.Id != id) continue;
            if (accounts.Length != 1 || row.Binding is { } b && b.Target != RecoveryIdentity(channel)
                || history.Length == 1 && !(string.Equals(history[0], $"{channel.Host} / {channel.User}", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(history[0], "tag:" + channel.DisplayName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(channel.DisplayName, user, StringComparison.OrdinalIgnoreCase)
                        && channels.Count(c => string.Equals(c.DisplayName, channel.DisplayName, StringComparison.OrdinalIgnoreCase)) == 1))
            { blockers.Add("target_unverified"); continue; }
            var server = _agentSessions.FindExisting(channel)?.Server;
            if (server?.CurrentGeneration is not { } generation || server.CurrentWindowsSession(generation) is not int session
                || session != accounts[0].Id) { blockers.Add("agent_offline_or_session_changed"); continue; }
            result.Add(new(channel.Id, channel.User, RecoveryIdentity(channel), server, generation, session));
        }
        if (result.Count == 0 || all && secondary.Any(s => result.Count(t => t.Session == s.Id) != 1))
            blockers.Add("session_coverage_incomplete");
        return result.ToArray();
    }

    private static Task<McpReplyFrame> RecoveryCall(RecoveryTarget t, string op, string command, string key = "") =>
        t.Server.CallMcpAsync(t.Generation, new McpCallFrame { Op = op, Text = command, Key = key },
            TimeSpan.FromSeconds(3), CancellationToken.None, () => t.Server.IsCurrentGeneration(t.Generation));

    private static async Task<(string Evidence, string Review, string? Phase, string[] Issues)> SampleQueueAsync(
        RecoveryTarget target, string command, string[] scripts, string guard)
    {
        var issues = new List<string>();
        if (await RecoveryCall(target, "queue_capabilities", "") is not { Ok: true, Data: "queue_recovery_v1" })
            return ("", "", null, ["agent_probe_unsupported"]);
        var reply = await RecoveryCall(target, guard.Length == 0 ? "queue_inspect" : "queue_guard", command, guard);
        if (!reply.Ok || !target.Server.IsCurrentGeneration(target.Generation)) return ("", "", null, ["agent_probe_failed"]);
        using var document = JsonDocument.Parse(reply.Data);
        var data = document.RootElement;
        if (data.GetProperty("session").GetInt32() != target.Session || data.GetProperty("command").GetString() != command)
            return ("", "", null, ["agent_target_changed"]);
        if (!data.GetProperty("idle").GetBoolean()) issues.Add("agent_busy");
        if (!data.GetProperty("released").GetBoolean()) issues.Add("input_not_released");
        if (guard.Length > 0 && !data.GetProperty("guarded").GetBoolean()) issues.Add("guard_failed");
        var sample = data.GetProperty("sample");
        if (sample.ValueKind != JsonValueKind.Array || sample.GetArrayLength() != 2 || sample[1].GetArrayLength() == 0)
            return ("", "", null, [.. issues, "process_snapshot_incomplete"]);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var script in scripts)
        {
            names.Add(Path.GetFileNameWithoutExtension(script));
            switch (Path.GetExtension(script).ToLowerInvariant())
            {
                case ".bat": case ".cmd": names.Add("cmd"); break;
                case ".ps1": names.UnionWith(["powershell", "pwsh"]); break;
                case ".py": case ".pyw": names.UnionWith(["python", "pythonw", "py"]); break;
                case ".jar": names.UnionWith(["java", "javaw"]); break;
            }
        }
        var rows = sample[1].EnumerateArray().Select(p => (Pid: p[0].GetUInt32(), Name: p[2].GetString()!)).ToArray();
        if (sample[0].GetBoolean() || rows.Any(p => names.Contains(Path.GetFileNameWithoutExtension(p.Name))))
            issues.Add("script_process_candidate");
        var phase = data.GetProperty("phase").GetString();
        if (phase is not ("" or "done" or "error" or "stopped")) issues.Add("agent_terminal_invalid");
        var evidence = Journal.Digest(new { target.Identity, target.Generation, target.Session, command, scripts, phase,
            epoch = data.GetProperty("epoch").GetUInt64(), sample });
        var review = $"{target.Channel} / {target.User}（会话 {target.Session}）\n" + string.Join("、", rows.Select(p => $"{p.Name} [{p.Pid}]"));
        return (evidence, review, phase == "" ? null : phase, issues.ToArray());
    }

    private static async Task<bool> ConfirmRecoveryAsync(QueueOperation row, RecoveryTicket ticket)
    {
        var dialog = new ContentDialog { Title = "核查并结案旧队列", PrimaryButtonText = "确认结案", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            Text = $"操作 {row.OperationId} · 命令 {row.CommandId ?? "未绑定"}\n{ticket.Review}\n代理空闲，未发现匹配进程，输入已释放。结案不会重发任务，也不表示业务成功。" });
        var checks = new[] { "我已核实原账户、通道与任务", "我已核对进程清单，脚本和关联子进程均已退出", "我已核实输入释放，并同意上述结论" }
            .Select(text => new CheckBox { Content = text }).ToArray();
        foreach (var check in checks)
        {
            check.Click += (_, _) => dialog.IsPrimaryButtonEnabled = checks.All(c => c.IsChecked == true);
            panel.Children.Add(check);
        }
        dialog.Content = new ScrollViewer { Content = panel, MaxHeight = 430 };
        return await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && checks.All(c => c.IsChecked == true);
    }

    internal async Task<object?> RecoverQueueAsync(JsonElement args, Func<bool> authorized)
    {
        bool Allowed() => Config.McpAllowControl && authorized();
        string Text(string name) => args.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
        var action = Text("action");
        var resolve = action == "recovery_resolve";
        if (!Allowed() || _resolvingQueue || !LocalMcpAccess.QueueActionAllowed(Config.ConditionalQueueEnabled, action)) return null;
        if (action == "recovery_list" && args.EnumerateObject().Count() == 1)
            return new { operations = QueueJournal.Pending().Select(r => new { controller_id = r.Controller, operation_id = r.OperationId,
                run_id = r.RunId, stale_owner = r.Owner != _conditionalOwner, channel_id = r.Binding?.Channel,
                last_known_dispatch_stage = r.LastDispatch, user_action_required = r.Owner != _conditionalOwner,
                next_action = r.Owner == _conditionalOwner ? "receipt" : "recovery_inspect" }).ToArray() };
        string[] fields = ["action", "controller_id", "operation_id", "run_id"];
        if (resolve) fields = [.. fields, "expected_revision", "confirmation", "outcome", "reason_code", "confirm_resolution"];
        if ((!resolve && action != "recovery_inspect") || args.EnumerateObject().Count() != fields.Length
            || fields.Any(k => !args.TryGetProperty(k, out var p) || (k == "confirm_resolution" ? p.ValueKind != JsonValueKind.True : !Journal.Token(Text(k))))) return null;
        var row = QueueJournal.Pending().SingleOrDefault(r => r.Controller == Text("controller_id") && r.OperationId == Text("operation_id")
            && r.RunId == Text("run_id") && r.Owner != _conditionalOwner && r.Status == "accepted");
        if (row is null) return null;
        var prior = _recoveryTicket;
        if (resolve && (prior is null || Text("confirmation") != prior.Secret || Text("expected_revision") != prior.Revision
            || row.Revision != prior.Revision || Text("outcome") != prior.Outcome || Text("reason_code") != prior.Reason
            || Environment.TickCount64 >= prior.Until || !RecoveryIdle())) return null;
        _recoveryTicket = null;
        _resolvingQueue = true;
        var guard = resolve ? Guid.NewGuid().ToString("N") : "";
        RecoveryTarget[] targets = [];
        try
        {
            if (resolve && !await ConfirmRecoveryAsync(row, prior!)) return new { resolved = false, reason_code = "user_declined" };
            string[] history = row.Binding is null && row.CommandId is { } cmd ? await Task.Run(() => DispatchTargets(cmd)) : [];
            var issues = new List<string>();
            if (!Allowed() || !RecoveryIdle() || resolve && Environment.TickCount64 >= prior!.Until) issues.Add("controller_not_ready");
            targets = RecoveryTargets(row, history, issues, out var scripts, out var channel);
            var start = Environment.TickCount64;
            var samples = await Task.WhenAll(targets.Where(_ => issues.Count == 0).Select(t => SampleQueueAsync(t, row.CommandId ?? "", scripts, guard)));
            issues.AddRange(samples.SelectMany(s => s.Issues));
            var phases = samples.Where(s => s.Phase is not null).ToArray();
            if (phases.Length > 1) issues.Add("conflicting_agent_terminal");
            var phase = phases.FirstOrDefault().Phase;
            if (samples.Length == targets.Length && samples.Where((s, i) => s.Phase is not null && targets[i].Channel != channel).Any())
                issues.Add("terminal_channel_mismatch");
            if (phase == "done" && row.TaskReceipts?.Any(t => t.is_abnormal == true) == true)
                issues.Add("conflicting_task_result");
            var evidence = Journal.Digest(new { history, channel, scripts, results = samples.Select(s => s.Evidence) });
            bool Current() => Allowed() && RecoveryIdle() && Environment.TickCount64 - start < 8000
                && (!resolve || Environment.TickCount64 < prior!.Until)
                && targets.All(t => t.Server.IsCurrentGeneration(t.Generation) && Config.Rdp.Channels.Any(c => c.Id == t.Channel
                    && RecoveryIdentity(c) == t.Identity && ReferenceEquals(_agentSessions.FindExisting(c)?.Server, t.Server)));
            if (!Current()) issues.Add("evidence_changed");
            var (outcome, reason, label) = phase is not null ? ("reconcile_agent", "verified_agent_terminal", $"核对代理原终态：{phase}")
                : row.CommandId is null ? ("interrupted", "dispatch_interrupted", "派发前中断")
                : ("outcome_unknown", "terminal_evidence_lost", "原执行结果未知");
            if (resolve)
            {
                if (issues.Count != 0 || evidence != prior!.Evidence || prior.Outcome != outcome || Environment.TickCount64 >= prior.Until) return null;
                var status = phase switch { "done" => "completed", "error" => "failed", "stopped" => "cancelled", _ => outcome };
                return QueueJournal.ResolveStale(row.Controller, row.OperationId, row.RunId!, _conditionalOwner, prior.Revision,
                    status, reason, evidence, channel, phase, Current)?.Public(_conditionalOwner);
            }
            var ok = issues.Count == 0;
            if (ok)
            {
                var review = $"结论：{label}\n任务：{string.Join("、", (row.TaskReceipts ?? []).Select(t => t.task_id))}\n脚本：{string.Join("、", scripts)}\n"
                    + string.Join("\n", samples.Select(s => s.Review));
                _recoveryTicket = new(Guid.NewGuid().ToString("N"), row.Revision, evidence, outcome, reason, Environment.TickCount64 + 120000, review);
            }
            return new { controller_id = row.Controller, operation_id = row.OperationId, run_id = row.RunId, revision = row.Revision,
                channel_id = channel, checked_channels = targets.Select(t => t.Channel).ToArray(), agent_terminal = phase,
                agent_state = issues.Contains("agent_busy") ? "busy" : ok ? "idle" : "unknown",
                script_processes = issues.Contains("script_process_candidate") ? "candidate_alive" : ok ? "no_match" : "unknown",
                input_release = issues.Contains("input_not_released") ? "pending" : ok ? "released" : "unknown",
                blockers = issues.Distinct().ToArray(), can_resolve = ok, allowed_outcomes = ok ? new[] { outcome } : Array.Empty<string>(),
                reason_code = ok ? reason : null, confirmation = ok ? _recoveryTicket?.Secret : null, evidence_at = DateTimeOffset.UtcNow };
        }
        finally
        {
            if (resolve)
            {
                // Guard release is best effort; the agent also enforces a monotonic deadline.
                foreach (var target in targets)
                {
                    try { await RecoveryCall(target, "queue_release", "", guard); }
                    catch (Exception e) { FailureLog.Write("queue.guard-release", code: e.HResult, localOnly: true); }
                }
            }
            _resolvingQueue = false;
        }
    }
}
