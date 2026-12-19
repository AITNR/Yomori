using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

// The MCP shape is deliberately independent from the serialized local configuration.
internal static partial class McpConfiguration
{
    internal sealed record Options(
        bool show_embedded_rdp_fps, int event_line_limit, bool trim_working_set_on_idle,
        string client_mode, string decode_backend, string render_backend, bool audio_enabled,
        int connect_timeout_seconds, bool gfx_enabled, bool low_chroma_avc444)
    {
        internal static Options Capture(AppConfig c) => new(c.ShowEmbeddedRdpFps, c.EventLineLimit, c.TrimWorkingSetOnIdle,
            ClientModes.Normalize(c.Rdp.ClientMode), DecodeBackends.Normalize(c.Rdp.DecodeBackend), RenderBackends.Normalize(c.Rdp.RenderBackend),
            c.Rdp.AudioEnabled, c.Rdp.ConnectTimeoutSeconds, c.Rdp.GfxEnabled, c.Rdp.LowChromaAvc444);

        internal void ApplyTo(AppConfig c)
        {
            c.ShowEmbeddedRdpFps = show_embedded_rdp_fps;
            c.EventLineLimit = event_line_limit;
            c.TrimWorkingSetOnIdle = trim_working_set_on_idle;
            c.Rdp.ClientMode = client_mode;
            c.Rdp.DecodeBackend = decode_backend;
            c.Rdp.RenderBackend = render_backend;
            c.Rdp.AudioEnabled = audio_enabled;
            c.Rdp.ConnectTimeoutSeconds = connect_timeout_seconds;
            c.Rdp.GfxEnabled = gfx_enabled;
            c.Rdp.LowChromaAvc444 = low_chroma_avc444;
        }
    }

    internal sealed record Channel(string id, string name, bool enabled, int desktop_width, int desktop_height,
        bool configured, bool is_local, bool input_locked)
    {
        internal static Channel Capture(RdpChannel c) => new(c.Id, c.Name, c.Enabled, c.DesktopWidth, c.DesktopHeight,
            c.IsConfigured, RdpTargets.IsLocal(c.Host), c.InputLocked);

        internal void ApplyTo(RdpChannel c)
        {
            c.Name = name;
            c.Enabled = enabled;
            c.DesktopWidth = desktop_width;
            c.DesktopHeight = desktop_height;
        }
    }

    internal sealed record ManagedTask(string? task_id, string kind, int order, bool enabled,
        string name, string? project_id, bool managed)
    {
        internal static ManagedTask Capture(TaskConfig t) => new(
            ConditionalQueueJournal.Token(t.McpTaskId) ? t.McpTaskId : null,
            t.TaskKind, t.Order, t.Enabled, t.DisplayName, t.ScriptProjectId, IsManaged(t));
    }

    internal sealed record PublicSubtask(string id, string name, string kind, int delay_seconds, bool enabled, bool bound)
    {
        internal static PublicSubtask Capture(SubtaskConfig step)
            => new(step.Id, step.Name, step.Kind, step.DelaySeconds, step.Enabled, SubtaskBound(step));
    }

    private static readonly byte[] RevisionKey = RandomNumberGenerator.GetBytes(32);

    internal static string ScopeRevision(RdpChannel channel, IEnumerable<TaskConfig> tasks)
    {
        // Salt before exposing a revision of hidden execution bindings; never return the bindings.
        return Convert.ToHexString(HMACSHA256.HashData(RevisionKey, JsonSerializer.SerializeToUtf8Bytes(
            new { channel = Channel.Capture(channel), channel.Host, channel.User, channel.CredentialSaved, tasks }))).ToLowerInvariant();
    }

    internal static bool IsManaged(TaskConfig t) => t.IsScriptTask && !string.IsNullOrEmpty(t.ScriptProjectId)
        && ConditionalQueueJournal.Token(t.McpTaskId);

    // Never expose a path, command or click profile. Known local material is selected by stable ID.
    internal static bool SubtaskBound(SubtaskConfig step) => step.Kind switch
    {
        SubtaskConfig.ScriptKind => !string.IsNullOrWhiteSpace(step.ScriptPath),
        SubtaskConfig.GuiClickKind => step.Locator is "annotated" or "template" or "uia"
            && !string.IsNullOrWhiteSpace(step.ProfilePath),
        _ => false,
    };

    internal static object PublicTaskDetail(TaskConfig task) => new
    {
        task = ManagedTask.Capture(task), preset_id = task.LaunchPresetId, timeout_minutes = task.TimeoutMinutes,
        subtask_count = task.Subtasks.Count, has_entry = task.HasScriptPath,
    };

    internal static bool Fields(JsonElement obj, params string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) return false;
        return true;
    }

    internal static string? Text(JsonElement obj, string name) => obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool OptionalPage(JsonElement obj, out int? limit, out string? cursor)
    {
        cursor = null;
        limit = null;
        if (obj.TryGetProperty("limit", out var size))
        {
            if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out var n) || n is < 1 or > McpBrowse.MaxLimit)
                return false;
            limit = n;
        }
        if (!obj.TryGetProperty("cursor", out var page)) return true;
        cursor = page.ValueKind == JsonValueKind.String ? page.GetString() : null;
        return cursor is { Length: > 0 and <= McpBrowse.MaxCursorLength };
    }

    private static bool Boolean(JsonElement obj, string name, ref bool field)
    {
        if (!obj.TryGetProperty(name, out var value)) return true;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        field = value.GetBoolean();
        return true;
    }

    private static bool Number(JsonElement obj, string name, int min, int max, ref int field)
    {
        if (!obj.TryGetProperty(name, out var value)) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var candidate) || candidate < min || candidate > max)
            return false;
        field = candidate;
        return true;
    }

    private static bool Exact(JsonElement obj, string name, string other, string auto, ref string field)
    {
        if (!obj.TryGetProperty(name, out _)) return true;
        var candidate = Text(obj, name);
        if (candidate != other && candidate != auto) return false;
        field = candidate!;
        return true;
    }

    internal static Options? PatchOptions(Options current, JsonElement patch)
    {
        if (!Fields(patch, "show_embedded_rdp_fps", "event_line_limit", "trim_working_set_on_idle", "client_mode", "decode_backend", "render_backend",
            "audio_enabled", "connect_timeout_seconds", "gfx_enabled", "low_chroma_avc444")
            || !patch.EnumerateObject().Any()) return null;
        var (fps, lineLimit, trim, mode, decode, render, audio, timeout, gfx, lowChroma) = current;
        if (!Boolean(patch, "show_embedded_rdp_fps", ref fps) || !Boolean(patch, "trim_working_set_on_idle", ref trim)
            || !Number(patch, "event_line_limit", ExternalLogDefaults.MinEventLines, ExternalLogDefaults.MaxEventLinesLimit, ref lineLimit)
            || !Exact(patch, "decode_backend", DecodeBackends.Software, DecodeBackends.Auto, ref decode)
            || !Exact(patch, "render_backend", RenderBackends.Software, RenderBackends.Auto, ref render)
            || !Boolean(patch, "audio_enabled", ref audio)
            || !Number(patch, "connect_timeout_seconds", 15, 600, ref timeout)
            || !Boolean(patch, "gfx_enabled", ref gfx) || !Boolean(patch, "low_chroma_avc444", ref lowChroma))
            return null;
        if (patch.TryGetProperty("client_mode", out _))
        {
            var requested = Text(patch, "client_mode");
            if (requested is not (ClientModes.Mstsc or ClientModes.Embedded or ClientModes.Mstscax or ClientModes.MstscaxCapture or ClientModes.DirectGpu))
                return null;
            mode = requested;
        }
        if (mode == ClientModes.DirectGpu && ((render == RenderBackends.Software && patch.TryGetProperty("render_backend", out _))
            || (!gfx && patch.TryGetProperty("gfx_enabled", out _)) || (lowChroma && patch.TryGetProperty("low_chroma_avc444", out _))))
            return null;
        if (patch.TryGetProperty("client_mode", out _) || patch.TryGetProperty("render_backend", out _))
            render = ClientModes.ResolveRenderBackend(mode, render);
        return new(fps, lineLimit, trim, mode, decode, render, audio, timeout, gfx, lowChroma);
    }

    internal static Channel? PatchChannel(Channel current, JsonElement patch, bool creating)
    {
        if (!Fields(patch, "name", "enabled", "desktop_width", "desktop_height") || !patch.EnumerateObject().Any())
            return null;
        var name = patch.TryGetProperty("name", out _) ? Text(patch, "name")?.Trim() : creating ? null : current.name;
        var enabled = current.enabled;
        var w = current.desktop_width;
        var h = current.desktop_height;
        if (name is not { Length: >= 1 and <= 64 } || name.Any(char.IsControl) ||
            !Boolean(patch, "enabled", ref enabled) || (enabled && !current.configured) ||
            !Number(patch, "desktop_width", RdpResolutions.MinWidth, RdpResolutions.MaxWidth, ref w) ||
            !Number(patch, "desktop_height", RdpResolutions.MinHeight, RdpResolutions.MaxHeight, ref h))
            return null;
        return current with { name = name, enabled = enabled, desktop_width = w, desktop_height = h };
    }

    internal static bool CanRemoveChannel(Channel channel, bool online, IEnumerable<TaskConfig> all)
        => !channel.enabled && !online && !all.Any(t => string.Equals(t.ChannelId, channel.id, StringComparison.OrdinalIgnoreCase));

    internal static (string Name, bool Enabled)? PatchTask(TaskConfig task, JsonElement patch)
    {
        if (!Fields(patch, "name", "enabled") || !patch.EnumerateObject().Any()) return null;
        var name = patch.TryGetProperty("name", out _) ? Text(patch, "name")?.Trim() : task.Name;
        var enabled = task.Enabled;
        return name is { Length: >= 1 and <= 64 } && !name.Any(char.IsControl) &&
            Boolean(patch, "enabled", ref enabled) && (!enabled || (task.HasScriptPath && task.Subtasks.All(s => !s.Enabled)))
            ? (name, enabled) : null;
    }

    internal static SubtaskConfig? PatchSubtask(SubtaskConfig? current, JsonElement patch)
    {
        if (!Fields(patch, "name", "delay_seconds", "enabled") || !patch.EnumerateObject().Any()) return null;
        var draft = current?.Clone() ?? new SubtaskConfig { Kind = SubtaskConfig.ScriptKind, Enabled = false };
        var name = patch.TryGetProperty("name", out _) ? Text(patch, "name")?.Trim() : current?.Name;
        var delay = draft.DelaySeconds;
        var enabled = draft.Enabled;
        if (name is not { Length: >= 1 and <= 64 } || name.Any(char.IsControl) ||
            !Number(patch, "delay_seconds", 0, 3600, ref delay) ||
            !Boolean(patch, "enabled", ref enabled) ||
            (enabled && (current?.Enabled != true || delay != current.DelaySeconds || !SubtaskBound(draft)))) return null;
        draft.Name = name;
        draft.DelaySeconds = delay;
        draft.Enabled = enabled;
        return draft;
    }

    internal static SubtaskConfig[]? ValidateSubtaskOrder(SubtaskConfig[] scoped, JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() != scoped.Length || scoped.Length < 2
            || scoped.Length > 128 || scoped.Any(step => step.Enabled)) return null;
        var matches = ids.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? FindExact(scoped, value.GetString(), step => step.Id) : null).ToArray();
        return matches.All(step => step is not null) && matches.Distinct().Count() == scoped.Length
            ? matches.Select(step => step!).ToArray() : null;
    }

    internal static T? FindExact<T>(IEnumerable<T> items, string? id, Func<T, string?> key) where T : class
        => ConditionalQueueJournal.Token(id) &&
           items.Where(x => string.Equals(key(x), id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var one]
           && key(one) == id ? one : null;

    internal static TaskConfig[]? ValidateTaskOrder(TaskConfig[] scoped, JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() != scoped.Length || scoped.Length < 2
            || scoped.Length > 128 || scoped.Any(t => t.Enabled || !IsManaged(t))) return null;
        var matches = ids.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? FindExact(scoped, value.GetString(), t => t.McpTaskId) : null).ToArray();
        return matches.All(t => t is not null) && matches.Distinct().Count() == scoped.Length
            ? matches.Select(t => t!).ToArray() : null;
    }
}
