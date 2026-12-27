using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private Task<object> ConfigToolAsync(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return Task.FromResult(Err("MCP_CONFIG_INVALID_ARGUMENTS"));
        var action = McpConfiguration.Text(args, "action");
        if (string.IsNullOrWhiteSpace(action) || action == "get") return ConfigReadAsync(args);
        if (action is "agent_check" or "agent_deploy")
            return ChannelAgentAsync(args, action == "agent_check" ? "check" : "deploy");
        return ConfigEditAsync(args);
    }

    private Task<object> ConfigReadAsync(JsonElement args) => OnUiAsync<object>(() =>
    {
        if (!McpConfiguration.Fields(args, "action", "section", "channel_id", "task_id", "limit", "cursor") ||
            !McpConfiguration.OptionalPage(args, out var limit, out var cursor))
            return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        var scope = McpConfiguration.Text(args, "channel_id");
        var useScope = args.TryGetProperty("channel_id", out _);
        if (useScope && !McpConfiguration.IsToken(scope)) return Err("MCP_CONFIG_INVALID_CHANNEL");
        var hasPage = limit is not null || cursor is not null;
        var section = McpConfiguration.Text(args, "section") ?? "settings";
        var useTask = args.TryGetProperty("task_id", out _);
        if (useTask && section is not ("tasks" or "subtasks" or "task_library")) return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        if (section == "calendar")
        {
            if (useScope || useTask || hasPage) return Err("MCP_CONFIG_INVALID_ARGUMENTS");
            return PublicCalendar();
        }
        if (section == "task_library")
        {
            if (useScope || useTask && hasPage) return Err("MCP_CONFIG_INVALID_ARGUMENTS");
            return PublicTaskLibrary(useTask ? McpConfiguration.Text(args, "task_id") : null, limit, cursor);
        }
        if (section == "settings" && !useScope && !hasPage) return PublicSettings();
        if (section == "layout" && !useScope && !hasPage) return PublicLayout();
        if (section == "appearance" && !useScope && !hasPage) return PublicAppearance();
        if (section == "notifications" && !useScope && !hasPage) return PublicNotifications();
        if (section == "channels" && !useScope) return ChannelPage(limit, cursor);
        if (section == "materials" && !useScope)
            return ConfigPage(McpSubtaskMaterial.List(McpMaterialRoot), "config-materials", limit, cursor, section, null);
        var channel = FindConfigChannel(scope);
        if (channel is null) return Err("MCP_CONFIG_INVALID_CHANNEL");
        if (section == "channels" && !hasPage) return PublicChannel(channel);
        if (section == "tasks" && !useTask) return TaskPage(channel, limit, cursor);
        if (!useTask || section == "tasks" && hasPage) return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        var task = FindConfigTask(channel.Id, McpConfiguration.Text(args, "task_id"));
        if (task is null) return Err("MCP_CONFIG_INVALID_TASK");
        return section == "subtasks" ? SubtaskPage(channel, task, limit, cursor) : Ok(new
        {
            section, channel_id = channel.Id, revision = TaskRevision(channel),
            details = McpConfiguration.PublicTaskDetail(task),
        });
    });

    private Task<object> ConfigEditAsync(JsonElement args) => OnUiAsync<object>(() =>
    {
        var action = args.ValueKind == JsonValueKind.Object ? McpConfiguration.Text(args, "action") : null;
        var allowed = action switch
        {
            "settings_update" or "layout_update" or "appearance_update" or "notifications_update" or "channel_create"
                => new[] { "action", "expected_revision", "patch" },
            "channel_update" => new[] { "action", "expected_revision", "channel_id", "patch" },
            "channel_remove" => new[] { "action", "expected_revision", "channel_id" },
            "task_create" => new[] { "action", "expected_revision", "channel_id", "patch" },
            "task_update" => new[] { "action", "expected_revision", "channel_id", "task_id", "patch" },
            "task_reorder" => new[] { "action", "expected_revision", "channel_id", "task_ids" },
            "task_remove" => new[] { "action", "expected_revision", "channel_id", "task_id" },
            "task_move" => new[] { "action", "expected_revision", "channel_id", "task_id", "target_channel_id", "target_revision" },
            "subtask_create" => new[] { "action", "expected_revision", "channel_id", "task_id", "patch" },
            "subtask_update" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_id", "patch" },
            "subtask_reorder" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_ids" },
            "subtask_remove" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_id" },
            "subtask_bind" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_id", "material_id" },
            "calendar_task_create" => new[] { "action", "expected_revision", "patch" },
            "calendar_task_update" or "calendar_task_archive"
                => new[] { "action", "expected_revision", "task_id", "patch" },
            "calendar_task_remove" => new[] { "action", "expected_revision", "task_id" },
            "calendar_rule_replace" => new[] { "action", "expected_revision", "rule", "slots" },
            "calendar_rule_restore" => new[] { "action", "expected_revision", "rule" },
            _ => Array.Empty<string>(),
        };
        if (allowed.Length == 0 || !McpConfiguration.Fields(args, allowed))
            return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        var revision = McpConfiguration.Text(args, "expected_revision");
        if (args.TryGetProperty("expected_revision", out _) && revision is not { Length: 64 })
            return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        if (!_vm.CanEditMcpConfiguration) return Err("MCP_CONFIG_BUSY");
        args.TryGetProperty("patch", out var patch);
        if (action.StartsWith("calendar_", StringComparison.Ordinal))
        {
            // Loopback alone does not identify the caller of a change affecting a future run.
            if (!_access.TokenRequired) return Err("MCP_CALENDAR_WRITE_REQUIRES_TOKEN");
            return EditCalendar(action, revision, args);
        }
        var scoped = McpConfiguration.Text(args, "channel_id");
        var target = FindConfigChannel(scoped);
        return action switch
        {
            "settings_update" => EditPublicSettings(revision, patch),
            "layout_update" => EditPublicLayout(revision, patch),
            "appearance_update" => EditPublicAppearance(revision, patch),
            "notifications_update" => EditPublicNotifications(revision, patch),
            "channel_create" => CreatePublicChannel(revision, patch),
            "channel_update" when target is not null => EditPublicChannel(target, revision, patch),
            "channel_remove" when target is not null => RemovePublicChannel(target, revision),
            "task_create" or "task_update" or "task_reorder" or "task_remove" or "task_move" when target is not null
                => EditPublicTask(target, action, revision, patch, args),
            "subtask_create" or "subtask_update" or "subtask_reorder" or "subtask_remove" or "subtask_bind" when target is not null
                => EditPublicSubtask(target, action, revision, patch, args),
            _ => Err("MCP_CONFIG_INVALID_CHANNEL"),
        };
    });

    private object PublicSettings()
    {
        var settings = McpConfiguration.Options.Capture(_vm.Config);
        return Ok(new { section = "settings", revision = McpConfiguration.Digest(settings), settings });
    }

    private object EditPublicSettings(string? revision, JsonElement patch)
    {
        var before = McpConfiguration.Options.Capture(_vm.Config);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchOptions(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_SETTING");
        var modeChanged = before.client_mode != after.client_mode;
        if (before != after && !_vm.SaveMcpConfiguration(() => after.ApplyTo(_vm.Config), () => before.ApplyTo(_vm.Config)))
            return Err("MCP_CONFIG_SAVE_FAILED");
        if (before != after) _vm.RefreshMcpDisplayPreferences(clientModeChanged: modeChanged);
        return PublicSettings();
    }

    private object PublicLayout()
    {
        var layout = McpConfiguration.Layout.Capture(_vm.Config.Window);
        return Ok(new { section = "layout", revision = McpConfiguration.Digest(layout), layout });
    }

    private object EditPublicLayout(string? revision, JsonElement patch)
    {
        var window = _vm.Config.Window;
        var before = McpConfiguration.Layout.Capture(window);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchLayout(before, patch, _vm.Config.Rdp.Channels);
        if (after is null) return Err("MCP_CONFIG_INVALID_LAYOUT");
        if (McpConfiguration.Digest(before) == McpConfiguration.Digest(after)) return PublicLayout();
        if (!_vm.SaveMcpConfiguration(() => after.ApplyTo(window), () => before.ApplyTo(window)))
            return Err("MCP_CONFIG_SAVE_FAILED");
        _vm.RefreshMcpDisplayPreferences(clientModeChanged: false);
        return PublicLayout();
    }

    private object PublicAppearance()
    {
        var appearance = McpConfiguration.Appearance.Capture(_vm.Config);
        return Ok(new { section = "appearance", revision = McpConfiguration.Digest(appearance), appearance });
    }

    private object EditPublicAppearance(string? revision, JsonElement patch)
    {
        var before = McpConfiguration.Appearance.Capture(_vm.Config);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchAppearance(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_APPEARANCE");
        if (before != after)
        {
            if (!_vm.SaveMcpConfiguration(() => after.ApplyTo(_vm.Config), () => before.ApplyTo(_vm.Config)))
                return Err("MCP_CONFIG_SAVE_FAILED");
            _vm.RefreshMcpAppearance();
        }
        return PublicAppearance();
    }

    private object PublicNotifications()
    {
        var notifications = McpConfiguration.Notifications.Capture(_vm.Config.Rdp);
        return Ok(new { section = "notifications", revision = McpConfiguration.Digest(notifications), notifications });
    }

    private object EditPublicNotifications(string? revision, JsonElement patch)
    {
        var before = McpConfiguration.Notifications.Capture(_vm.Config.Rdp);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchNotifications(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_NOTIFICATIONS");
        if (before != after && !_vm.SaveMcpConfiguration(() => after.ApplyTo(_vm.Config.Rdp), () => before.ApplyTo(_vm.Config.Rdp)))
            return Err("MCP_CONFIG_SAVE_FAILED");
        return PublicNotifications();
    }

    private RdpChannel? FindConfigChannel(string? id)
        => McpConfiguration.FindExact(_vm.Config.Rdp.Channels, id, c => c.Id);

    private TaskConfig? FindConfigTask(string channelId, string? id)
    {
        var scoped = ScopedConfigTasks(channelId);
        return McpConfiguration.FindExact(scoped, id, t => t.McpTaskId)
            ?? scoped.FirstOrDefault(t => string.Equals(t.DisplayName, id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Name, id, StringComparison.OrdinalIgnoreCase));
    }

    private McpConfiguration.Channel[] ChannelRows() => _vm.Config.Rdp.Channels.Select(McpConfiguration.Channel.Capture).ToArray();
    private object ChannelPage(int? limit, string? cursor) => ConfigPage(ChannelRows(), "config-channels", limit, cursor, "channels", null);

    private static object PublicChannel(RdpChannel channel)
    {
        var fields = McpConfiguration.Channel.Capture(channel);
        return Ok(new { section = "channels", channel = fields, revision = McpConfiguration.Digest(fields) });
    }

    private object CreatePublicChannel(string? revision, JsonElement patch)
    {
        var rows = ChannelRows();
        if (revision is not null && revision != McpConfiguration.Digest(rows)) return Err("MCP_CONFIG_STALE");
        if (rows.Length >= 128) return Err("MCP_CONFIG_LIMIT");
        var fresh = new RdpChannel { Id = RdpChannel.NewId(), Host = RdpTargets.DefaultHost, Enabled = false,
            DesktopWidth = RdpResolutions.DefaultWidth, DesktopHeight = RdpResolutions.DefaultHeight };
        if (rows.Any(row => string.Equals(row.id, fresh.Id, StringComparison.OrdinalIgnoreCase)))
            return Err("MCP_CONFIG_CONFLICT");
        var after = McpConfiguration.PatchChannel(McpConfiguration.Channel.Capture(fresh), patch, creating: true);
        if (after is null) return Err("MCP_CONFIG_INVALID_CHANNEL_FIELDS");
        after.ApplyTo(fresh);
        var list = _vm.Config.Rdp.Channels;
        return _vm.SaveMcpConfiguration(() => list.Add(fresh), () => list.Remove(fresh), channelsChanged: true)
            ? PublicChannel(fresh) : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private object EditPublicChannel(RdpChannel channel, string? revision, JsonElement patch)
    {
        if (channel.AllInputLocked) return Err("CHANNEL_CONTROL_LOCKED");
        var before = McpConfiguration.Channel.Capture(channel);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchChannel(before, patch, creating: false);
        if (after is null) return Err("MCP_CONFIG_INVALID_CHANNEL_FIELDS");
        if (before != after && !_vm.SaveMcpConfiguration(() => after.ApplyTo(channel), () => before.ApplyTo(channel), channelsChanged: true))
            return Err("MCP_CONFIG_SAVE_FAILED");
        return PublicChannel(channel);
    }

    private object RemovePublicChannel(RdpChannel channel, string? revision)
    {
        if (channel.AllInputLocked) return Err("CHANNEL_CONTROL_LOCKED");
        var before = McpConfiguration.Channel.Capture(channel);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var list = _vm.Config.Rdp.Channels;
        var index = list.IndexOf(channel);
        var removedTasks = _vm.Tasks.Select((t, i) => (Task: t, Index: i))
            .Where(x => string.Equals(x.Task.ChannelId, channel.Id, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var saved = _vm.SaveMcpConfiguration(() =>
        {
            list.RemoveAt(index);
            for (var i = removedTasks.Length - 1; i >= 0; i--) _vm.Tasks.Remove(removedTasks[i].Task);
        }, () =>
        {
            list.Insert(index, channel);
            foreach (var item in removedTasks)
                _vm.Tasks.Insert(Math.Min(item.Index, _vm.Tasks.Count), item.Task);
        }, channelsChanged: true, tasksChanged: removedTasks.Length > 0);
        return saved ? Ok(new { status = "removed", channel_id = channel.Id, removed_tasks = removedTasks.Length })
            : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private IEnumerable<TaskConfig> FullConfigScope(string id) => _vm.Tasks.Where(t =>
        string.Equals(t.ChannelId, id, StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Order);
    private TaskConfig[] ScopedConfigTasks(string id) => FullConfigScope(id).Where(t => !t.IsFinishTask).ToArray();
    private string TaskRevision(RdpChannel channel) => McpConfiguration.ScopeRevision(channel, FullConfigScope(channel.Id));

    private object TaskPage(RdpChannel channel, int? limit = null, string? cursor = null)
        => ConfigPage(ScopedConfigTasks(channel.Id).Select(McpConfiguration.TaskRow.Capture).ToArray(),
            "config-tasks:" + channel.Id, limit, cursor, "tasks", channel.Id, TaskRevision(channel));

    private object SubtaskPage(RdpChannel channel, TaskConfig task, int? limit = null, string? cursor = null)
        => ConfigPage(task.Subtasks.Select(McpConfiguration.PublicSubtask.Capture).ToArray(),
            "config-subtasks:" + channel.Id + ":" + task.McpTaskId, limit, cursor, "subtasks", channel.Id,
            TaskRevision(channel), task.McpTaskId);

    private static object ConfigPage<T>(T[] rows, string scope, int? limit, string? cursor, string section, string? channelId,
        string? revision = null, string? taskId = null)
    {
        var page = McpBrowse.Slice(rows, scope + ":" + revision, limit, cursor, row => row!);
        return page is null ? Err("MCP_CONFIG_INVALID_PAGE") : Ok(new { section, channel_id = channelId,
            task_id = taskId, revision = revision ?? McpConfiguration.Digest(rows),
            total = page.Total, items = page.Items, nextCursor = page.NextCursor });
    }

    private object EditPublicTask(RdpChannel channel, string action, string? revision, JsonElement patch, JsonElement args)
    {
        var scoped = ScopedConfigTasks(channel.Id);
        if (revision is not null && revision != TaskRevision(channel))
            return Err("MCP_CONFIG_STALE");
        object Page() => TaskPage(channel);
        if (action == "task_create")
        {
            var fresh = McpConfiguration.PatchTask(null, channel.Id, patch);
            if (fresh is null) return Err("MCP_CONFIG_INVALID_TASK_FIELDS");
            TaskConfig? addedFinish = null;
            var saved = _vm.SaveMcpConfiguration(() =>
            {
                fresh.Order = _vm.Tasks.Count + 1;
                _vm.Tasks.Add(fresh);
                addedFinish = TaskScopePlanner.EnsureFinishTask(_vm.Tasks, channel.Id, _vm.Config.Rdp.Channels);
            }, () =>
            {
                _vm.Tasks.Remove(fresh);
                if (addedFinish is not null) _vm.Tasks.Remove(addedFinish);
            }, tasksChanged: true);
            return saved ? Ok(new { status = "created", channel_id = channel.Id, revision = TaskRevision(channel),
                details = McpConfiguration.PublicTaskDetail(fresh) }) : Err("MCP_CONFIG_SAVE_FAILED");
        }
        if (action == "task_reorder")
        {
            if (!args.TryGetProperty("task_ids", out var ids) || McpConfiguration.ValidateTaskOrder(scoped, ids) is not { } ordered)
                return Err("MCP_CONFIG_INVALID_TASK_ORDER");
            return scoped.SequenceEqual(ordered) ||
                _vm.SaveMcpConfiguration(() => TaskScopePlanner.ApplyScopeSequence(ordered), () => { }, tasksChanged: true)
                ? Page() : Err("MCP_CONFIG_SAVE_FAILED");
        }
        var task = FindConfigTask(channel.Id, McpConfiguration.Text(args, "task_id"));
        if (task is null) return Err("MCP_CONFIG_INVALID_TASK");
        if (action == "task_move") return MovePublicTask(channel, task, args);
        if (action == "task_update")
        {
            var after = McpConfiguration.PatchTask(task, channel.Id, patch);
            if (after is null) return Err("MCP_CONFIG_INVALID_TASK_FIELDS");
            var before = task.Clone();
            var saved = _vm.SaveMcpConfiguration(() => ApplyTaskFields(after, task), () => ApplyTaskFields(before, task), tasksChanged: true);
            return saved ? Ok(new { status = "updated", channel_id = channel.Id, revision = TaskRevision(channel),
                details = McpConfiguration.PublicTaskDetail(task) }) : Err("MCP_CONFIG_SAVE_FAILED");
        }
        var taskIndex = _vm.Tasks.IndexOf(task);
        return _vm.SaveMcpConfiguration(() => _vm.Tasks.RemoveAt(taskIndex), () => _vm.Tasks.Insert(taskIndex, task), tasksChanged: true)
            ? Page() : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private static void ApplyTaskFields(TaskConfig from, TaskConfig to)
    {
        to.Name = from.Name;
        to.Enabled = from.Enabled;
        to.ScriptPath = from.ScriptPath;
        to.UseArgs = from.UseArgs;
        to.Args = from.Args;
        to.TimeoutMinutes = from.TimeoutMinutes;
        to.WaitMode = from.WaitMode;
        to.TimeoutAction = from.TimeoutAction;
        to.CloseGameOnScriptExit = from.CloseGameOnScriptExit;
        to.ScriptProjectId = from.ScriptProjectId;
    }

    private object MovePublicTask(RdpChannel source, TaskConfig task, JsonElement args)
    {
        var target = FindConfigChannel(McpConfiguration.Text(args, "target_channel_id"));
        if (target is null || ReferenceEquals(target, source))
            return Err("MCP_CONFIG_INVALID_CHANNEL");
        var targetRevision = McpConfiguration.Text(args, "target_revision");
        if (targetRevision is not null && targetRevision != TaskRevision(target)) return Err("MCP_CONFIG_TARGET_STALE");
        var targetTasks = FullConfigScope(target.Id).ToArray();
        var previousChannelId = task.ChannelId;
        TaskConfig? addedFinish = null;
        var saved = _vm.SaveMcpConfiguration(() =>
        {
            TaskScopePlanner.MoveToScope(_vm.Tasks, task, target.Id, _vm.Config.Rdp.Channels);
            if (!targetTasks.Any(t => t.IsFinishTask))
                addedFinish = TaskScopePlanner.EnsureFinishTask(_vm.Tasks, target.Id, _vm.Config.Rdp.Channels);
        }, () =>
        {
            task.ChannelId = previousChannelId;
            if (addedFinish is not null) _vm.Tasks.Remove(addedFinish);
        }, tasksChanged: true);
        return saved ? Ok(new { status = "moved", channel_id = target.Id, source_revision = TaskRevision(source),
            revision = TaskRevision(target), details = McpConfiguration.PublicTaskDetail(task) }) : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private object EditPublicSubtask(RdpChannel channel, string action, string? revision, JsonElement patch, JsonElement args)
    {
        if (revision is not null && revision != TaskRevision(channel)) return Err("MCP_CONFIG_STALE");
        var parent = FindConfigTask(channel.Id, McpConfiguration.Text(args, "task_id"));
        if (parent is null) return Err("MCP_CONFIG_INVALID_TASK");
        var current = parent.Subtasks.ToArray();
        List<SubtaskConfig> next;
        if (action == "subtask_create")
        {
            if (current.Length >= 128 || McpConfiguration.PatchSubtask(null, patch) is not { } fresh)
                return Err("MCP_CONFIG_INVALID_SUBTASK_FIELDS");
            next = current.Append(fresh).ToList();
        }
        else if (action == "subtask_reorder")
        {
            if (!args.TryGetProperty("subtask_ids", out var ids) || McpConfiguration.ValidateSubtaskOrder(current, ids) is not { } ordered)
                return Err("MCP_CONFIG_INVALID_SUBTASK_ORDER");
            if (current.SequenceEqual(ordered)) return SubtaskPage(channel, parent);
            next = ordered.ToList();
        }
        else
        {
            var child = McpConfiguration.FindExact(current, McpConfiguration.Text(args, "subtask_id"), step => step.Id);
            if (child is null) return Err("MCP_CONFIG_INVALID_SUBTASK");
            if (action == "subtask_update")
            {
                if (McpConfiguration.PatchSubtask(child, patch) is not { } updated)
                    return Err("MCP_CONFIG_INVALID_SUBTASK_FIELDS");
                next = current.Select(step => ReferenceEquals(step, child) ? updated : step).ToList();
            }
            else if (action == "subtask_bind")
            {
                var materialId = McpConfiguration.Text(args, "material_id");
                var material = McpSubtaskMaterial.Read(McpMaterialRoot, materialId);
                if (material is null) return Err("MCP_CONFIG_INVALID_SUBTASK_MATERIAL");
                var updated = child.Clone();
                updated.Kind = SubtaskConfig.GuiClickKind;
                updated.ProfilePath = material.Path;
                updated.Locator = "annotated";
                updated.Enabled = true;
                next = current.Select(step => ReferenceEquals(step, child) ? updated : step).ToList();
            }
            else
            {
                next = current.Where(step => !ReferenceEquals(step, child)).ToList();
            }
        }
        return _vm.TrySaveSubtasks(parent, next, fromMcp: true)
            ? SubtaskPage(channel, parent) : Err("MCP_CONFIG_SAVE_FAILED");
    }
}
