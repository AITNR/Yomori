using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private object ReadManagedScriptSettings(JsonElement args)
    {
        if (!args.TryGetProperty("task_id", out _) && McpConfiguration.Fields(args, "section", "channel_id", "limit", "cursor")
            && McpConfiguration.OptionalPage(args, out var limit, out var cursor)
            && FindConfigChannel(McpConfiguration.Text(args, "channel_id")) is { Enabled: true } channel && RdpTargets.IsLocal(channel.Host))
        {
            var rows = (_vm.Config.ManagedScriptProfiles ?? []).Where(p => ManagedScriptSettings.Valid(p) && p.ChannelId == channel.Id)
                .Select(p => new { task_id = p.TaskId, script_id = p.ScriptId, preset_id = p.PresetId }).ToArray();
            return ConfigPage(rows, "config-script-settings", limit, cursor, "script_settings", channel.Id);
        }
        if (!McpConfiguration.Fields(args, "section", "channel_id", "task_id", "script_id", "preset_id"))
            return Err("MCP_SCRIPT_SETTINGS_INVALID_ARGUMENTS");
        return ManagedScriptSettingsTarget(args, out var error) is { } target
            ? Ok(PublicManagedScriptSettings(target)) : Err(error);
    }

    private ManagedScriptProfile? ManagedScriptSettingsTarget(JsonElement args, out string error)
    {
        error = "MCP_SCRIPT_SETTINGS_NOT_ENROLLED";
        var channel = McpConfiguration.Text(args, "channel_id");
        var taskId = McpConfiguration.Text(args, "task_id");
        var script = McpConfiguration.Text(args, "script_id");
        var preset = McpConfiguration.Text(args, "preset_id");
        if (!ConditionalQueueJournal.Token(channel) || !ConditionalQueueJournal.Token(taskId)
            || !ConditionalQueueJournal.Token(script) || !ConditionalQueueJournal.Token(preset)
            || _vm.Config.ManagedScriptProfiles is not { Count: > 0 } profiles
            || FindConfigChannel(channel) is not { } configured || configured.Id != channel
            || !configured.Enabled || !RdpTargets.IsLocal(configured.Host))
            return null;
        var matches = profiles.Where(p => string.Equals(p?.TaskId, taskId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1 || !ManagedScriptSettings.Valid(matches[0])) return null;
        var profile = matches[0];
        if (profile.ChannelId != channel || profile.ScriptId != script || profile.PresetId != preset) return null;
        var tasks = _vm.Tasks.Where(task => string.Equals(task.McpTaskId, taskId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (tasks.Length != 1 || profile.TaskId != taskId || tasks[0].ChannelId != channel) return null;
        if (ManagedScriptSettings.Conflict(tasks[0], profile) is { } reason)
        {
            error = "MCP_SCRIPT_SETTINGS_CONFLICT_" + reason;
            return null;
        }
        if (!ManagedScriptSettings.CheckEntry(profile, tasks[0].ScriptPath))
        {
            error = "MCP_SCRIPT_SETTINGS_ENTRY_CHANGED";
            return null;
        }
        return profile;
    }

    private object PublicManagedScriptSettings(ManagedScriptProfile p)
    {
        var adapter = ManagedScriptSettings.Adapter(p)!;
        return new
        {
            section = "script_settings", channel_id = p.ChannelId, task_id = p.TaskId,
            script_id = p.ScriptId, preset_id = p.PresetId, package_version = p.PackageVersion,
            revision = ManagedScriptSettings.Revision(p),
            settings = new Dictionary<string, object> { [adapter.Field] = p.Domain },
            options = new Dictionary<string, string[]> { [adapter.Field] = adapter.Values },
            applies_to = "conditional_queue", queue_enabled = _vm.Config.ConditionalQueueEnabled,
            confirm_edits = _vm.Config.McpConfirmScriptEdits,
            rollback_available = p.PreviousDomain is not null, run_on_save = false,
        };
    }

    private object EditManagedScriptSettings(string action, JsonElement args)
    {
        var update = action == "script_settings_update";
        if (!McpConfiguration.Fields(args, update
                ? ["action", "channel_id", "task_id", "script_id", "preset_id", "expected_revision", "patch", "confirmation"]
                : ["action", "channel_id", "task_id", "script_id", "preset_id", "expected_revision", "confirmation"]))
            return Err("MCP_SCRIPT_SETTINGS_INVALID_ARGUMENTS");
        if (McpConfiguration.Text(args, "expected_revision") is not { Length: 64 } revision)
            return Err("MCP_SCRIPT_SETTINGS_INVALID_ARGUMENTS");
        if (!_vm.CanEditMcpConfiguration) return Err("MCP_CONFIG_BUSY");
        if (ManagedScriptSettingsTarget(args, out var error) is not { } current) return Err(error);
        if (ManagedScriptSettings.Revision(current) != revision) return Err("MCP_SCRIPT_SETTINGS_STALE");
        string? domain;
        if (update)
        {
            if (!args.TryGetProperty("patch", out var patch)
                || !ManagedScriptSettings.Adapter(current)!.TryRead(patch, out domain))
                return Err("MCP_SCRIPT_SETTINGS_FIELD_NOT_ALLOWED");
        }
        else
        {
            domain = current.PreviousDomain;
            if (domain is null) return Err("MCP_SCRIPT_SETTINGS_NO_ROLLBACK");
        }
        if (domain == current.Domain) return Ok(PublicManagedScriptSettings(current));
        if (current.RevisionSequence == long.MaxValue) return Err("MCP_SCRIPT_SETTINGS_REVISION_EXHAUSTED");
        var next = current with
        {
            Domain = domain!,
            PreviousDomain = update ? current.Domain : null,
            RevisionSequence = current.RevisionSequence + 1,
        };
        if (_vm.ReadManagedScriptSettingsBaseline() is not { } baseline)
            return Err("MCP_SCRIPT_SETTINGS_LOCAL_CONFIG_CHANGED");
        var preview = new
        {
            action, channel_id = current.ChannelId, task_id = current.TaskId,
            script_id = current.ScriptId, preset_id = current.PresetId, package_version = current.PackageVersion,
            revision, next_revision = ManagedScriptSettings.Revision(next),
            before = current.Domain, after = next.Domain, run_on_save = false,
        };
        if ((_vm.Config.McpConfirmScriptEdits || args.TryGetProperty("confirmation", out _))
            && ConfirmConfigChange(preview, args, Convert.ToHexString(SHA256.HashData(baseline))) is { } pending)
            return pending;
        return _vm.SaveManagedScriptSettings(baseline, current, next)
            ? Ok(PublicManagedScriptSettings(next))
            : Err("MCP_SCRIPT_SETTINGS_SAVE_FAILED");
    }
}
