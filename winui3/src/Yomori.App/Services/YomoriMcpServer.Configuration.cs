using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private Task<object> ConfigToolAsync(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return Task.FromResult(Err("MCP_CONFIG_INVALID_ARGUMENTS"));
        var action = McpConfiguration.Text(args, "action");
        var section = McpConfiguration.Text(args, "section");
        if (section is "tasks" or "subtasks" || (action != null && (action.StartsWith("task_", StringComparison.Ordinal)
                || action.StartsWith("subtask_", StringComparison.Ordinal))))
            return Task.FromResult(Err("LEGACY_QUEUE_RETIRED：请改用 task_library / calendar 及 calendar_task_* 或 calendar_rule_replace。"));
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
        if (useTask && section != "task_library") return Err("MCP_CONFIG_INVALID_ARGUMENTS");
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
        return Err("MCP_CONFIG_INVALID_ARGUMENTS");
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
        if (!_edits.CanEdit) return Err("MCP_CONFIG_BUSY");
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
            _ => Err("MCP_CONFIG_INVALID_CHANNEL"),
        };
    });

    private object PublicSettings()
    {
        var settings = _edits.Options;
        return Ok(new { section = "settings", revision = McpConfiguration.Digest(settings), settings });
    }

    private object EditPublicSettings(string? revision, JsonElement patch)
    {
        var before = _edits.Options;
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchOptions(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_SETTING");
        var modeChanged = before.client_mode != after.client_mode;
        if (before != after && !_edits.Save(before, after))
            return Err("MCP_CONFIG_SAVE_FAILED");
        if (before != after) _edits.RefreshDisplay(modeChanged);
        return PublicSettings();
    }

    private object PublicLayout()
    {
        var layout = _edits.Layout;
        return Ok(new { section = "layout", revision = McpConfiguration.Digest(layout), layout });
    }

    private object EditPublicLayout(string? revision, JsonElement patch)
    {
        var before = _edits.Layout;
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchLayout(before, patch, _edits.Channels);
        if (after is null) return Err("MCP_CONFIG_INVALID_LAYOUT");
        if (McpConfiguration.Digest(before) == McpConfiguration.Digest(after)) return PublicLayout();
        if (!_edits.Save(before, after))
            return Err("MCP_CONFIG_SAVE_FAILED");
        _edits.RefreshDisplay(false);
        return PublicLayout();
    }

    private object PublicAppearance()
    {
        var appearance = _edits.Appearance;
        return Ok(new { section = "appearance", revision = McpConfiguration.Digest(appearance), appearance });
    }

    private object EditPublicAppearance(string? revision, JsonElement patch)
    {
        var before = _edits.Appearance;
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchAppearance(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_APPEARANCE");
        if (before != after)
        {
            if (!_edits.Save(before, after))
                return Err("MCP_CONFIG_SAVE_FAILED");
            _edits.RefreshAppearance();
        }
        return PublicAppearance();
    }

    private object PublicNotifications()
    {
        var notifications = _edits.Notifications;
        return Ok(new { section = "notifications", revision = McpConfiguration.Digest(notifications), notifications });
    }

    private object EditPublicNotifications(string? revision, JsonElement patch)
    {
        var before = _edits.Notifications;
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchNotifications(before, patch);
        if (after is null) return Err("MCP_CONFIG_INVALID_NOTIFICATIONS");
        if (before != after && !_edits.Save(before, after))
            return Err("MCP_CONFIG_SAVE_FAILED");
        return PublicNotifications();
    }

    private RdpChannel? FindConfigChannel(string? id)
        => McpConfiguration.FindExact(_edits.Channels, id, c => c.Id);

    private McpConfiguration.Channel[] ChannelRows() => _edits.Channels.Select(McpConfiguration.Channel.Capture).ToArray();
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
        return _edits.Add(fresh)
            ? PublicChannel(fresh) : Err("MCP_CONFIG_SAVE_FAILED");
    }

    private object EditPublicChannel(RdpChannel channel, string? revision, JsonElement patch)
    {
        if (channel.AllInputLocked) return Err("CHANNEL_CONTROL_LOCKED");
        var before = McpConfiguration.Channel.Capture(channel);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        var after = McpConfiguration.PatchChannel(before, patch, creating: false);
        if (after is null) return Err("MCP_CONFIG_INVALID_CHANNEL_FIELDS");
        if (before != after && !_edits.Save(channel, before, after))
            return Err("MCP_CONFIG_SAVE_FAILED");
        return PublicChannel(channel);
    }

    private object RemovePublicChannel(RdpChannel channel, string? revision)
    {
        if (channel.AllInputLocked) return Err("CHANNEL_CONTROL_LOCKED");
        var before = McpConfiguration.Channel.Capture(channel);
        if (revision is not null && revision != McpConfiguration.Digest(before)) return Err("MCP_CONFIG_STALE");
        if (_edits.RemovalBusy) return Err("MCP_CONFIG_BUSY");
        var id = channel.Id;
        return _edits.Remove(channel, out var count)
            ? Ok(new { status = "removed", channel_id = id, removed_definitions = count })
            : Err("MCP_CHANNEL_REFERENCED_OR_SAVE_FAILED：请在通道设置检查每日、周、日期及环境绑定；不会自动删除任务。");
    }

    private static object ConfigPage<T>(T[] rows, string scope, int? limit, string? cursor, string section, string? channelId,
        string? revision = null, string? taskId = null)
    {
        var page = McpBrowse.Slice(rows, scope + ":" + revision, limit, cursor, row => row!);
        return page is null ? Err("MCP_CONFIG_INVALID_PAGE") : Ok(new { section, channel_id = channelId,
            task_id = taskId, revision = revision ?? McpConfiguration.Digest(rows),
            total = page.Total, items = page.Items, nextCursor = page.NextCursor });
    }

}
