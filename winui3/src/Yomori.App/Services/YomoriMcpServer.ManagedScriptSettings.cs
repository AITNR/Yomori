using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private object ReadManagedScriptSettings(JsonElement args)
    {
        if (!McpConfiguration.Fields(args, "section", "channel_id", "task_id", "script_id", "preset_id"))
            return Err("MCP_SCRIPT_SETTINGS_INVALID_ARGUMENTS");
        return ManagedScriptSettingsTarget(args) is { } target
            ? Ok(PublicManagedScriptSettings(target))
            : Err("MCP_SCRIPT_SETTINGS_NOT_ENROLLED");
    }

    private ManagedScriptProfile? ManagedScriptSettingsTarget(JsonElement args)
    {
        var channel = McpConfiguration.Text(args, "channel_id");
        var taskId = McpConfiguration.Text(args, "task_id");
        var script = McpConfiguration.Text(args, "script_id");
        var preset = McpConfiguration.Text(args, "preset_id");
        if (!ConditionalQueueJournal.Token(channel) || !ConditionalQueueJournal.Token(taskId)
            || !ConditionalQueueJournal.Token(script) || !ConditionalQueueJournal.Token(preset)
            || _vm.Config.ManagedScriptProfiles is not { Count: > 0 and <= 32 } profiles
            || FindConfigChannel(channel) is not { } configured || configured.Id != channel
            || !configured.Enabled || !RdpTargets.IsLocal(configured.Host))
            return null;
        var matches = profiles.Where(p => p?.TaskId == taskId).Take(2).ToArray();
        if (matches.Length != 1 || !ManagedScriptSettings.Valid(matches[0])) return null;
        var profile = matches[0];
        if (profile.ChannelId != channel || profile.ScriptId != script || profile.PresetId != preset) return null;
        var tasks = _vm.Tasks.Where(task => task.McpTaskId == taskId).Take(2).ToArray();
        if (tasks.Length != 1 || tasks[0].ChannelId != channel || !tasks[0].IsScriptTask
            || !ManagedScriptSettings.CheckEntry(profile, tasks[0].ScriptPath)) return null;
        return profile;
    }

    private static object PublicManagedScriptSettings(ManagedScriptProfile p) => new
    {
        section = "script_settings", channel_id = p.ChannelId, task_id = p.TaskId,
        script_id = p.ScriptId, preset_id = p.PresetId, package_version = p.PackageVersion,
        revision = ManagedScriptSettings.Revision(p),
        settings = new { tacet_domain = p.Domain, use_stamina_cubes = false, exit_after = false },
        options = new { tacet_domain = new[] { "chenxin", "fangqing-xifeng" } },
        rollback_available = p.PreviousDomain is not null, run_on_save = false,
    };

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
        if (ManagedScriptSettingsTarget(args) is not { } current) return Err("MCP_SCRIPT_SETTINGS_NOT_ENROLLED");
        if (ManagedScriptSettings.Revision(current) != revision) return Err("MCP_SCRIPT_SETTINGS_STALE");
        string? domain;
        if (update)
        {
            if (!args.TryGetProperty("patch", out var patch)
                || !McpConfiguration.Fields(patch, "tacet_domain")
                || McpConfiguration.Text(patch, "tacet_domain") is not ("chenxin" or "fangqing-xifeng"))
                return Err("MCP_SCRIPT_SETTINGS_FIELD_NOT_ALLOWED");
            domain = McpConfiguration.Text(patch, "tacet_domain");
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
        if (ConfirmConfigChange(preview, args, Convert.ToHexString(SHA256.HashData(baseline))) is { } pending)
            return pending;
        return _vm.SaveManagedScriptSettings(baseline, current, next)
            ? Ok(PublicManagedScriptSettings(next))
            : Err("MCP_SCRIPT_SETTINGS_SAVE_FAILED");
    }
}
