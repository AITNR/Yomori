using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly ScriptConfirmations _configConfirmations = new();

    private Task<object> ConfigReadAsync(JsonElement args) => OnUiAsync<object>(() =>
    {
        if (args.ValueKind == JsonValueKind.Object && McpConfiguration.Text(args, "section") == "script_settings") return ReadManagedScriptSettings(args);
        if (!McpConfiguration.Fields(args, "section", "channel_id", "task_id", "limit", "cursor") ||
            !McpConfiguration.OptionalPage(args, out var limit, out var cursor))
            return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        var scope = McpConfiguration.Text(args, "channel_id");
        var useScope = args.TryGetProperty("channel_id", out _);
        if (useScope && !ConditionalQueueJournal.Token(scope)) return Err("MCP_CONFIG_INVALID_CHANNEL");
        var hasPage = limit is not null || cursor is not null;
        var section = McpConfiguration.Text(args, "section");
        var useTask = args.TryGetProperty("task_id", out _);
        if (useTask && section is not ("tasks" or "subtasks")) return Err("MCP_CONFIG_INVALID_ARGUMENTS");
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
        var task = McpConfiguration.FindExact(ScopedConfigTasks(channel.Id), McpConfiguration.Text(args, "task_id"), t => t.McpTaskId);
        if (task is null) return Err("MCP_CONFIG_INVALID_TASK");
        return section == "subtasks" ? SubtaskPage(channel, task, limit, cursor) : Ok(new
        {
            section, channel_id = channel.Id, revision = TaskRevision(channel),
            details = McpConfiguration.PublicTaskDetail(task),
        });
    });

    private Task<object> ConfigEditAsync(JsonElement args) => OnUiAsync<object>(() =>
    {
        if (!_vm.Config.McpAllowControl) return Err("MCP_CONFIG_CONTROL_DISABLED");
        var action = args.ValueKind == JsonValueKind.Object ? McpConfiguration.Text(args, "action") : null;
        if (action is "script_settings_update" or "script_settings_rollback")
            return EditManagedScriptSettings(action, args);
        var allowed = action switch
        {
            "settings_update" or "layout_update" or "appearance_update" or "notifications_update" or "channel_create"
                => new[] { "action", "expected_revision", "patch" },
            "channel_update" => new[] { "action", "expected_revision", "channel_id", "patch" },
            "channel_remove" => new[] { "action", "expected_revision", "channel_id", "confirmation" },
            "task_update" => new[] { "action", "expected_revision", "channel_id", "task_id", "patch" },
            "task_reorder" => new[] { "action", "expected_revision", "channel_id", "task_ids" },
            "task_remove" => new[] { "action", "expected_revision", "channel_id", "task_id", "confirmation" },
            "task_move" => new[] { "action", "expected_revision", "channel_id", "task_id", "target_channel_id", "target_revision", "confirmation" },
            "subtask_create" => new[] { "action", "expected_revision", "channel_id", "task_id", "patch" },
            "subtask_update" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_id", "patch" },
            "subtask_reorder" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_ids" },
            "subtask_remove" or "subtask_enable" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_id", "confirmation" },
            "subtask_bind" => new[] { "action", "expected_revision", "channel_id", "task_id", "subtask_id", "material_id", "confirmation" },
            _ => Array.Empty<string>(),
        };
        if (allowed.Length == 0 || !McpConfiguration.Fields(args, allowed)
            || McpConfiguration.Text(args, "expected_revision") is not { Length: 64 } revision)
            return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        if (!_vm.CanEditMcpConfiguration) return Err("MCP_CONFIG_BUSY");
        args.TryGetProperty("patch", out var patch);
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
            "channel_remove" when target is not null => RemovePublicChannel(target, revision, args),
            "task_update" or "task_reorder" or "task_remove" or "task_move" when target is not null
                => EditPublicTask(target, action, revision, patch, args),
            "subtask_create" or "subtask_update" or "subtask_reorder" or "subtask_remove" or "subtask_bind" or "subtask_enable" when target is not null
                => EditPublicSubtask(target, action, revision, patch, args),
            _ => Err("MCP_CONFIG_INVALID_CHANNEL"),
        };
    });

    private object PublicSettings()
    {
        var settings = McpConfiguration.Options.Capture(_vm.Config);
        return Ok(new { section = "settings", revision = ConditionalQueueJournal.Digest(settings), settings });
    }

    private object EditPublicSettings(string revision, JsonElement patch)
    {
        var before = McpConfiguration.Options.Capture(_vm.Config);
        if (revision != ConditionalQueueJournal.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchOptions(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_SETTING");
        var modeChanged = before.client_mode != after.client_mode;
        var connectionChanged = modeChanged || before.decode_backend != after.decode_backend || before.render_backend != after.render_backend
            || before.gfx_enabled != after.gfx_enabled || before.low_chroma_avc444 != after.low_chroma_avc444
            || before.audio_enabled != after.audio_enabled || before.connect_timeout_seconds != after.connect_timeout_seconds;
        if (connectionChanged && ListRuntimesUnsafe().Any(r => r.State != "Disconnected" || r.AgentOnline))
            return Err("MCP_CONFIG_GRAPHICS_CHANNEL_ACTIVE");
        if (before != after && !_vm.SaveMcpConfiguration(() => after.ApplyTo(_vm.Config), () => before.ApplyTo(_vm.Config)))
            return Err("MCP_CONFIG_SAVE_FAILED");
        if (before != after) _vm.RefreshMcpDisplayPreferences(clientModeChanged: modeChanged);
        return PublicSettings();
    }

    private object PublicLayout()
    {
        var layout = McpConfiguration.Layout.Capture(_vm.Config.Window);
        return Ok(new { section = "layout", revision = ConditionalQueueJournal.Digest(layout), layout });
    }

    private object EditPublicLayout(string revision, JsonElement patch)
    {
        var window = _vm.Config.Window;
        var before = McpConfiguration.Layout.Capture(window);
        if (revision != ConditionalQueueJournal.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchLayout(before, patch, _vm.Config.Rdp.Channels);
        if (after is null) return Err("MCP_CONFIG_INVALID_LAYOUT");
        if (revision == ConditionalQueueJournal.Digest(after)) return PublicLayout();
        if (!_vm.SaveMcpConfiguration(() => after.ApplyTo(window), () => before.ApplyTo(window)))
            return Err("MCP_CONFIG_SAVE_FAILED");
        _vm.RefreshMcpDisplayPreferences(clientModeChanged: false);
        return PublicLayout();
    }

    private object PublicAppearance()
    {
        var appearance = McpConfiguration.Appearance.Capture(_vm.Config);
        return Ok(new { section = "appearance", revision = ConditionalQueueJournal.Digest(appearance), appearance });
    }

    private object EditPublicAppearance(string revision, JsonElement patch)
    {
        var before = McpConfiguration.Appearance.Capture(_vm.Config);
        if (revision != ConditionalQueueJournal.Digest(before)) return Err("MCP_CONFIG_STALE");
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
        return Ok(new { section = "notifications", revision = ConditionalQueueJournal.Digest(notifications), notifications });
    }

    private object EditPublicNotifications(string revision, JsonElement patch)
    {
        var before = McpConfiguration.Notifications.Capture(_vm.Config.Rdp);
        if (revision != ConditionalQueueJournal.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchNotifications(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_NOTIFICATIONS");
        if (before != after && !_vm.SaveMcpConfiguration(() => after.ApplyTo(_vm.Config.Rdp), () => before.ApplyTo(_vm.Config.Rdp)))
            return Err("MCP_CONFIG_SAVE_FAILED");
        return PublicNotifications();
    }

    private RdpChannel? FindConfigChannel(string? id)
        => McpConfiguration.FindExact(_vm.Config.Rdp.Channels, id, c => c.Id);

    private McpConfiguration.Channel[] ChannelRows() => _vm.Config.Rdp.Channels.Select(McpConfiguration.Channel.Capture).ToArray();
    private object ChannelPage(int? limit, string? cursor) => ConfigPage(ChannelRows(), "config-channels", limit, cursor, "channels", null);

    private static object PublicChannel(RdpChannel channel)
    {
        var fields = McpConfiguration.Channel.Capture(channel);
        return Ok(new { section = "channels", channel = fields, revision = ConditionalQueueJournal.Digest(fields) });
    }

    private object CreatePublicChannel(string revision, JsonElement patch)
    {
        var rows = ChannelRows();
        if (revision != ConditionalQueueJournal.Digest(rows)) return Err("MCP_CONFIG_STALE");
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

    private bool ConfigChannelOnline(RdpChannel channel)
    {
        var runtime = BuildRuntime(channel, ClientModes.Normalize(_vm.RdpSettings.ClientMode), createAgent: false);
        return runtime.State != "Disconnected" || runtime.AgentOnline;
    }

    private object EditPublicChannel(RdpChannel channel, string revision, JsonElement patch)
    {
        var before = McpConfiguration.Channel.Capture(channel);
        if (revision != ConditionalQueueJournal.Digest(before)) return Err("MCP_CONFIG_STALE");
        if (ConfigChannelOnline(channel)) return Err("MCP_CONFIG_CHANNEL_ACTIVE");
        var after = McpConfiguration.PatchChannel(before, patch, creating: false);
        if (after is null) return Err("MCP_CONFIG_INVALID_CHANNEL_FIELDS");
        if (before != after && !_vm.SaveMcpConfiguration(() => after.ApplyTo(channel), () => before.ApplyTo(channel), channelsChanged: true))
            return Err("MCP_CONFIG_SAVE_FAILED");
        return PublicChannel(channel);
    }

    private object RemovePublicChannel(RdpChannel channel, string revision, JsonElement args)
    {
        var before = McpConfiguration.Channel.Capture(channel);
        if (revision != ConditionalQueueJournal.Digest(before)) return Err("MCP_CONFIG_STALE");
        if (before.configured || channel.CredentialSaved || !McpConfiguration.CanRemoveChannel(before, ConfigChannelOnline(channel), _vm.Tasks))
            return Err("MCP_CONFIG_CHANNEL_REMOVE_REQUIRES_UI");
        var preview = new { action = "channel_remove", channel_id = channel.Id, channel = before.name, revision };
        if (ConfirmConfigChange(preview, args) is { } pending) return pending;
        var list = _vm.Config.Rdp.Channels;
        var index = list.IndexOf(channel);
        return _vm.SaveMcpConfiguration(() => list.RemoveAt(index), () => list.Insert(index, channel), channelsChanged: true)
            ? Ok(new { status = "removed", channel_id = channel.Id }) : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private IEnumerable<TaskConfig> FullConfigScope(string id) => _vm.Tasks.Where(t =>
        string.Equals(t.ChannelId, id, StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Order);
    private TaskConfig[] ScopedConfigTasks(string id) => FullConfigScope(id).Where(t => !t.IsFinishTask).ToArray();
    private string TaskRevision(RdpChannel channel) => McpConfiguration.ScopeRevision(channel, FullConfigScope(channel.Id));

    private object TaskPage(RdpChannel channel, int? limit = null, string? cursor = null)
        => ConfigPage(ScopedConfigTasks(channel.Id).Select(McpConfiguration.ManagedTask.Capture).ToArray(),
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
            task_id = taskId, revision = revision ?? ConditionalQueueJournal.Digest(rows),
            total = page.Total, items = page.Items, nextCursor = page.NextCursor });
    }

    private object EditPublicTask(RdpChannel channel, string action, string revision, JsonElement patch, JsonElement args)
    {
        var scoped = ScopedConfigTasks(channel.Id);
        if (revision != TaskRevision(channel))
            return Err("MCP_CONFIG_STALE");
        object Page() => TaskPage(channel);
        if (action == "task_reorder")
        {
            if (!args.TryGetProperty("task_ids", out var ids) || McpConfiguration.ValidateTaskOrder(scoped, ids) is not { } ordered)
                return Err("MCP_CONFIG_TASKS_MUST_BE_STABLE_DISABLED_MANAGED");
            return scoped.SequenceEqual(ordered) ||
                _vm.SaveMcpConfiguration(() => TaskScopePlanner.ApplyScopeSequence(ordered), () => { }, tasksChanged: true)
                ? Page() : Err("MCP_CONFIG_SAVE_FAILED");
        }
        var task = McpConfiguration.FindExact(scoped, McpConfiguration.Text(args, "task_id"), t => t.McpTaskId);
        if (task is null || !McpConfiguration.IsManaged(task) || task.Enabled) return Err("MCP_CONFIG_TASK_MUST_BE_DISABLED_MANAGED");
        if (action == "task_move") return MovePublicTask(channel, task, revision, args);
        if (action == "task_update")
        {
            var after = McpConfiguration.PatchTask(task, patch);
            if (after is null) return Err("MCP_CONFIG_INVALID_TASK_FIELDS");
            var before = (task.Name, task.Enabled);
            if (before != after.Value && !_vm.SaveMcpConfiguration(
                () => (task.Name, task.Enabled) = after.Value, () => (task.Name, task.Enabled) = before, tasksChanged: true))
                return Err("MCP_CONFIG_SAVE_FAILED");
            return Page();
        }
        if (task.HasSubtasks) return Err("MCP_CONFIG_TASK_WITH_SUBTASKS_REQUIRES_UI");
        var preview = new { action, channel_id = channel.Id, task_id = task.McpTaskId, name = task.DisplayName, revision };
        if (ConfirmConfigChange(preview, args) is { } pending) return pending;
        var taskIndex = _vm.Tasks.IndexOf(task);
        return _vm.SaveMcpConfiguration(() => _vm.Tasks.RemoveAt(taskIndex), () => _vm.Tasks.Insert(taskIndex, task), tasksChanged: true)
            ? Page() : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private object MovePublicTask(RdpChannel source, TaskConfig task, string sourceRevision, JsonElement args)
    {
        var target = FindConfigChannel(McpConfiguration.Text(args, "target_channel_id"));
        if (target is null || ReferenceEquals(target, source) || !source.IsConfigured || !target.IsConfigured
            || !RdpTargets.IsLocal(source.Host) || !RdpTargets.IsLocal(target.Host))
            return Err("MCP_CONFIG_MOVE_REQUIRES_DISTINCT_LOCAL_CHANNELS");
        var targetRevision = TaskRevision(target);
        if (McpConfiguration.Text(args, "target_revision") != targetRevision) return Err("MCP_CONFIG_TARGET_STALE");
        if (ConfigChannelOnline(source) || ConfigChannelOnline(target)) return Err("MCP_CONFIG_CHANNEL_ACTIVE");
        var targetTasks = FullConfigScope(target.Id).ToArray();
        if (!task.HasScriptPath || task.HasSubtasks || FullConfigScope(source.Id).Count(t => t.IsFinishTask) > 1 ||
            targetTasks.Count(t => t.IsFinishTask) > 1 ||
            targetTasks.Any(t => t.IsScriptTask &&
                (string.Equals(t.ScriptProjectId, task.ScriptProjectId, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(t.ScriptPath, task.ScriptPath, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(t.McpTaskId, task.McpTaskId, StringComparison.OrdinalIgnoreCase))))
            return Err("MCP_CONFIG_TASK_MOVE_REQUIRES_UI");
        var preview = new { action = "task_move", task_id = task.McpTaskId, source_channel_id = source.Id, target_channel_id = target.Id,
            source_revision = sourceRevision, target_revision = targetRevision, enabled = false, verify_target_entry_access = true };
        if (ConfirmConfigChange(preview, args) is { } pending) return pending;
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

    private object EditPublicSubtask(RdpChannel channel, string action, string revision, JsonElement patch, JsonElement args)
    {
        if (revision != TaskRevision(channel)) return Err("MCP_CONFIG_STALE");
        var parent = McpConfiguration.FindExact(ScopedConfigTasks(channel.Id), McpConfiguration.Text(args, "task_id"), t => t.McpTaskId);
        if (parent is null || parent.Enabled || !McpConfiguration.IsManaged(parent))
            return Err("MCP_CONFIG_TASK_MUST_BE_DISABLED_MANAGED");
        if (ConfigChannelOnline(channel)) return Err("MCP_CONFIG_CHANNEL_ACTIVE");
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
                return Err("MCP_CONFIG_SUBTASKS_MUST_BE_STABLE_DISABLED");
            if (current.SequenceEqual(ordered)) return SubtaskPage(channel, parent);
            next = ordered.ToList();
        }
        else
        {
            var child = McpConfiguration.FindExact(current, McpConfiguration.Text(args, "subtask_id"), step => step.Id);
            if (child is null) return Err("MCP_CONFIG_INVALID_SUBTASK");
            if (action == "subtask_update")
            {
                if (!child.Enabled && patch.ValueKind == JsonValueKind.Object &&
                    patch.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True)
                    return Err("MCP_CONFIG_SUBTASK_ACTIVATION_REQUIRES_UI");
                if (McpConfiguration.PatchSubtask(child, patch) is not { } updated)
                    return Err("MCP_CONFIG_INVALID_SUBTASK_FIELDS");
                next = current.Select(step => ReferenceEquals(step, child) ? updated : step).ToList();
            }
            else if (action is "subtask_bind" or "subtask_enable")
            {
                if (child.Enabled) return Err("MCP_CONFIG_DISABLE_SUBTASK_FIRST");
                var activating = action == "subtask_enable";
                if (!(child.Kind == SubtaskConfig.GuiClickKind ||
                    !activating && child.Kind == SubtaskConfig.ScriptKind && !McpConfiguration.SubtaskBound(child))
                    || !string.IsNullOrWhiteSpace(child.ScriptPath) || !string.IsNullOrWhiteSpace(child.Args))
                    return Err("MCP_CONFIG_UNMANAGED_SUBTASK");
                var materialId = activating
                    ? Path.GetFileNameWithoutExtension(child.ProfilePath)
                    : McpConfiguration.Text(args, "material_id");
                var material = McpSubtaskMaterial.Read(McpMaterialRoot, materialId);
                if (material is null || activating && (child.Locator != "annotated" ||
                    !string.Equals(child.ProfilePath, material.Path, StringComparison.OrdinalIgnoreCase)))
                    return Err("MCP_CONFIG_INVALID_SUBTASK_MATERIAL");
                var preview = new { action, channel_id = channel.Id, task_id = parent.McpTaskId, subtask_id = child.Id,
                    material_id = material.Id, material_digest = material.Digest, revision, effect = "configuration_only", starts_task = false };
                if (ConfirmConfigChange(preview, args) is { } pending) return pending;
                var updated = child.Clone();
                updated.Kind = SubtaskConfig.GuiClickKind;
                updated.ProfilePath = material.Path;
                updated.Locator = "annotated";
                updated.Enabled = activating;
                next = current.Select(step => ReferenceEquals(step, child) ? updated : step).ToList();
            }
            else
            {
                if (child.Enabled) return Err("MCP_CONFIG_DISABLE_SUBTASK_FIRST");
                var preview = new { action, channel_id = channel.Id, task_id = parent.McpTaskId, subtask_id = child.Id, revision };
                if (ConfirmConfigChange(preview, args) is { } pending) return pending;
                next = current.Where(step => !ReferenceEquals(step, child)).ToList();
            }
        }
        // Reuse WinUI's edit validation and commit with the existing MCP rollback protections.
        return _vm.TrySaveSubtasks(parent, next, fromMcp: true)
            ? SubtaskPage(channel, parent) : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private object? ConfirmConfigChange(object preview, JsonElement args, string? privateContext = null)
    {
        var digest = privateContext is null ? ConditionalQueueJournal.Digest(preview) : ConditionalQueueJournal.Digest(new { preview, privateContext });
        if (!args.TryGetProperty("confirmation", out _))
            return Ok(new { status = "confirmation_required", preview, confirmation = _configConfirmations.Issue(digest), expiresIn = 120 });
        var token = McpConfiguration.Text(args, "confirmation");
        return token is { Length: > 0 and <= 256 } && _configConfirmations.Consume(token, digest)
            ? null : Err("MCP_CONFIG_STALE_CONFIRMATION");
    }
}
