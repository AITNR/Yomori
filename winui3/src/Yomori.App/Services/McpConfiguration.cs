using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal static partial class McpConfiguration
{
    internal static bool IsToken(string? value) => ScriptTaskIdentity.IsToken(value);

    internal static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();

    internal sealed record Options(
        bool show_embedded_rdp_fps, int event_line_limit, bool trim_working_set_on_idle,
        string client_mode, string decode_backend, string render_backend, bool audio_enabled,
        int connect_timeout_seconds, bool gfx_enabled, bool low_chroma_avc444,
        bool auto_exit_after_done, bool shutdown_after_done, int shutdown_delay_seconds,
        bool rdp_enabled, bool auto_return_to_controller_session, bool uu_session_fix_enabled)
    {
        internal static Options Capture(AppConfig c) => new(c.ShowEmbeddedRdpFps, c.EventLineLimit, c.TrimWorkingSetOnIdle,
            ClientModes.Normalize(c.Rdp.ClientMode), DecodeBackends.Normalize(c.Rdp.DecodeBackend), RenderBackends.Normalize(c.Rdp.RenderBackend),
            c.Rdp.AudioEnabled, c.Rdp.ConnectTimeoutSeconds, c.Rdp.GfxEnabled, c.Rdp.LowChromaAvc444,
            c.AutoExitAfterDone, c.ShutdownAfterDone, c.ShutdownDelaySeconds,
            c.Rdp.Enabled, c.Rdp.AutoReturnToControllerSession, c.Rdp.UuSessionFixEnabled);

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
            c.AutoExitAfterDone = auto_exit_after_done;
            c.ShutdownAfterDone = shutdown_after_done;
            c.ShutdownDelaySeconds = shutdown_delay_seconds;
            c.Rdp.Enabled = rdp_enabled;
            c.Rdp.AutoReturnToControllerSession = auto_return_to_controller_session;
            c.Rdp.UuSessionFixEnabled = uu_session_fix_enabled;
        }
    }

    internal sealed record Channel(string id, string name, string host, string user, int agent_port,
        bool enabled, int desktop_width, int desktop_height, bool configured, bool is_local, bool input_locked)
    {
        internal static Channel Capture(RdpChannel c) => new(c.Id, c.Name, c.Host, c.User, c.AgentPort,
            c.Enabled, c.DesktopWidth, c.DesktopHeight, c.IsConfigured, RdpTargets.IsLocal(c.Host), c.InputLocked);

        internal void ApplyTo(RdpChannel c)
        {
            c.Name = name;
            c.Host = host;
            c.User = user;
            c.AgentPort = agent_port;
            c.Enabled = enabled;
            c.DesktopWidth = desktop_width;
            c.DesktopHeight = desktop_height;
            c.InputLocked = input_locked;
        }
    }

    internal sealed record TaskRow(string? task_id, string kind, int order, bool enabled,
        string name, string? project_id, string script_path, bool use_args, string args,
        string preset_id, int timeout_minutes, int subtask_count)
    {
        internal static TaskRow Capture(TaskConfig t) => new(
            IsToken(t.McpTaskId) ? t.McpTaskId : null,
            t.TaskKind, t.Order, t.Enabled, t.DisplayName, t.ScriptProjectId,
            t.ScriptPath, t.UseArgs, t.Args, t.LaunchPresetId, t.TimeoutMinutes, t.Subtasks.Count);
    }

    internal sealed record PublicSubtask(string id, string name, string kind, int delay_seconds, bool enabled,
        bool bound, string script_path, string args, string profile_path, string locator)
    {
        internal static PublicSubtask Capture(SubtaskConfig step)
            => new(step.Id, step.Name, step.Kind, step.DelaySeconds, step.Enabled, SubtaskBound(step),
                step.ScriptPath, step.Args, step.ProfilePath, step.Locator);
    }

    internal static string ScopeRevision(RdpChannel channel, IEnumerable<TaskConfig> tasks) =>
        Digest(new { channel = Channel.Capture(channel), tasks });

    internal static bool SubtaskBound(SubtaskConfig step) => step.Kind switch
    {
        SubtaskConfig.ScriptKind => !string.IsNullOrWhiteSpace(step.ScriptPath),
        SubtaskConfig.GuiClickKind => step.Locator is "annotated" or "template" or "uia"
            && !string.IsNullOrWhiteSpace(step.ProfilePath),
        _ => false,
    };

    internal static object PublicTaskDetail(TaskConfig task) => new
    {
        task = TaskRow.Capture(task),
        wait_mode = task.WaitMode,
        timeout_action = task.TimeoutAction,
        close_game_on_script_exit = task.CloseGameOnScriptExit,
        subtasks = task.Subtasks.Select(PublicSubtask.Capture).ToArray(),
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
            "audio_enabled", "connect_timeout_seconds", "gfx_enabled", "low_chroma_avc444",
            "auto_exit_after_done", "shutdown_after_done", "shutdown_delay_seconds",
            "rdp_enabled", "auto_return_to_controller_session", "uu_session_fix_enabled")
            || !patch.EnumerateObject().Any()) return null;
        var (fps, lineLimit, trim, mode, decode, render, audio, timeout, gfx, lowChroma,
            autoExit, shutdown, shutdownDelay, rdpEnabled, autoReturn, uuFix) = current;
        if (!Boolean(patch, "show_embedded_rdp_fps", ref fps) || !Boolean(patch, "trim_working_set_on_idle", ref trim)
            || !Number(patch, "event_line_limit", ExternalLogDefaults.MinEventLines, ExternalLogDefaults.MaxEventLinesLimit, ref lineLimit)
            || !Exact(patch, "decode_backend", DecodeBackends.Software, DecodeBackends.Auto, ref decode)
            || !Exact(patch, "render_backend", RenderBackends.Software, RenderBackends.Auto, ref render)
            || !Boolean(patch, "audio_enabled", ref audio)
            || !Number(patch, "connect_timeout_seconds", RdpConfig.MinConnectTimeout, RdpConfig.MaxConnectTimeout, ref timeout)
            || !Boolean(patch, "gfx_enabled", ref gfx) || !Boolean(patch, "low_chroma_avc444", ref lowChroma)
            || !Boolean(patch, "auto_exit_after_done", ref autoExit) || !Boolean(patch, "shutdown_after_done", ref shutdown)
            || !Number(patch, "shutdown_delay_seconds", 0, 3600, ref shutdownDelay)
            || !Boolean(patch, "rdp_enabled", ref rdpEnabled)
            || !Boolean(patch, "auto_return_to_controller_session", ref autoReturn)
            || !Boolean(patch, "uu_session_fix_enabled", ref uuFix))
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
        return new(fps, lineLimit, trim, mode, decode, render, audio, timeout, gfx, lowChroma,
            autoExit, shutdown, shutdownDelay, rdpEnabled, autoReturn, uuFix);
    }

    internal static Channel? PatchChannel(Channel current, JsonElement patch, bool creating)
    {
        if (!Fields(patch, "name", "host", "user", "agent_port", "enabled", "desktop_width", "desktop_height", "input_locked")
            || !patch.EnumerateObject().Any())
            return null;
        var name = patch.TryGetProperty("name", out _) ? Text(patch, "name")?.Trim() : creating ? null : current.name;
        var host = patch.TryGetProperty("host", out _) ? Text(patch, "host")?.Trim() : current.host;
        var user = patch.TryGetProperty("user", out _) ? Text(patch, "user")?.Trim() : current.user;
        var port = current.agent_port;
        var enabled = current.enabled;
        var inputLocked = current.input_locked;
        var w = current.desktop_width;
        var h = current.desktop_height;
        if (name is not { Length: >= 1 and <= 64 } || name.Any(char.IsControl) ||
            host is null || host.Length > 255 || host.Any(char.IsControl) ||
            user is null || user.Length > 128 || user.Any(char.IsControl) ||
            !Number(patch, "agent_port", 1024, 65535, ref port) ||
            !Boolean(patch, "enabled", ref enabled) ||
            !Boolean(patch, "input_locked", ref inputLocked) ||
            !Number(patch, "desktop_width", RdpResolutions.MinWidth, RdpResolutions.MaxWidth, ref w) ||
            !Number(patch, "desktop_height", RdpResolutions.MinHeight, RdpResolutions.MaxHeight, ref h))
            return null;
        return current with
        {
            name = name, host = host, user = user, agent_port = port, enabled = enabled,
            input_locked = inputLocked, desktop_width = w, desktop_height = h,
        };
    }

    internal static TaskConfig? PatchTask(TaskConfig? current, string channelId, JsonElement patch)
    {
        if (!Fields(patch, "name", "enabled", "script_path", "args", "use_args", "timeout_minutes",
            "wait_mode", "timeout_action", "close_game_on_script_exit", "project_id")
            || !patch.EnumerateObject().Any()) return null;
        var draft = current?.Clone() ?? new TaskConfig
        {
            McpTaskId = Guid.NewGuid().ToString("N"),
            TaskKind = TaskKinds.Script,
            ChannelId = channelId,
            Enabled = true,
            TimeoutMinutes = 30,
            TimeoutAction = TimeoutActions.KillAndContinue,
            WaitMode = WaitModes.DirectProcess,
            ConcurrentPolicy = ConcurrentPolicies.WaitAll,
        };
        var name = patch.TryGetProperty("name", out _) ? Text(patch, "name")?.Trim() : draft.Name;
        if (current is null && string.IsNullOrWhiteSpace(name))
            name = Path.GetFileNameWithoutExtension(Text(patch, "script_path") ?? "") is { Length: > 0 } stem ? stem : "新任务";
        if (name is not { Length: >= 1 and <= 64 } || name.Any(char.IsControl)) return null;
        draft.Name = name;

        var enabled = draft.Enabled;
        if (!Boolean(patch, "enabled", ref enabled)) return null;
        draft.Enabled = enabled;

        if (patch.TryGetProperty("script_path", out _))
        {
            var sp = Text(patch, "script_path")?.Trim();
            if (sp is null || sp.Length > 1024 || sp.Any(char.IsControl)) return null;
            draft.ScriptPath = sp;
        }
        if (patch.TryGetProperty("args", out _))
        {
            var raw = Text(patch, "args");
            if (raw is null || raw.Length > 2048 || raw.Any(char.IsControl)) return null;
            draft.Args = raw;
            if (!patch.TryGetProperty("use_args", out _)) draft.UseArgs = raw.Length > 0;
        }
        var useArgs = draft.UseArgs;
        if (!Boolean(patch, "use_args", ref useArgs)) return null;
        draft.UseArgs = useArgs;

        var timeout = draft.TimeoutMinutes;
        if (!Number(patch, "timeout_minutes", 1, 1440, ref timeout)) return null;
        draft.TimeoutMinutes = timeout;

        if (patch.TryGetProperty("wait_mode", out _))
        {
            var wm = Text(patch, "wait_mode")?.Trim();
            if (string.IsNullOrEmpty(wm) || wm.Length > 64) return null;
            draft.WaitMode = wm;
        }
        if (patch.TryGetProperty("timeout_action", out _))
        {
            var ta = Text(patch, "timeout_action")?.Trim();
            if (string.IsNullOrEmpty(ta) || ta.Length > 64) return null;
            draft.TimeoutAction = ta;
        }
        var closeGame = draft.CloseGameOnScriptExit;
        if (!Boolean(patch, "close_game_on_script_exit", ref closeGame)) return null;
        draft.CloseGameOnScriptExit = closeGame;

        if (patch.TryGetProperty("project_id", out _))
        {
            var pid = Text(patch, "project_id")?.Trim();
            if (pid is null || pid.Length > 128) return null;
            draft.ScriptProjectId = pid.Length == 0 ? null : pid;
        }
        return draft;
    }

    internal static SubtaskConfig? PatchSubtask(SubtaskConfig? current, JsonElement patch)
    {
        if (!Fields(patch, "name", "kind", "delay_seconds", "enabled", "script_path", "args", "profile_path", "locator")
            || !patch.EnumerateObject().Any()) return null;
        var draft = current?.Clone() ?? new SubtaskConfig { Kind = SubtaskConfig.ScriptKind, Enabled = true };
        var name = patch.TryGetProperty("name", out _) ? Text(patch, "name")?.Trim() : current?.Name;
        if (current is null && string.IsNullOrWhiteSpace(name)) name = "子任务";
        var delay = draft.DelaySeconds;
        var enabled = draft.Enabled;
        if (name is not { Length: >= 1 and <= 64 } || name.Any(char.IsControl) ||
            !Number(patch, "delay_seconds", 0, 3600, ref delay) ||
            !Boolean(patch, "enabled", ref enabled)) return null;
        if (patch.TryGetProperty("kind", out _))
        {
            var kind = Text(patch, "kind");
            if (kind is not (SubtaskConfig.ScriptKind or SubtaskConfig.GuiClickKind)) return null;
            draft.Kind = kind;
        }
        if (patch.TryGetProperty("script_path", out _))
        {
            var sp = Text(patch, "script_path")?.Trim();
            if (sp is null || sp.Length > 1024 || sp.Any(char.IsControl)) return null;
            draft.ScriptPath = sp;
        }
        if (patch.TryGetProperty("args", out _))
        {
            var a = Text(patch, "args");
            if (a is null || a.Length > 2048 || a.Any(char.IsControl)) return null;
            draft.Args = a;
        }
        if (patch.TryGetProperty("profile_path", out _))
        {
            var pp = Text(patch, "profile_path")?.Trim();
            if (pp is null || pp.Length > 1024 || pp.Any(char.IsControl)) return null;
            draft.ProfilePath = pp;
        }
        if (patch.TryGetProperty("locator", out _))
        {
            var loc = Text(patch, "locator")?.Trim();
            if (loc is null || loc.Length > 64) return null;
            draft.Locator = loc;
        }
        draft.Name = name;
        draft.DelaySeconds = delay;
        draft.Enabled = enabled;
        return draft;
    }

    internal static SubtaskConfig[]? ValidateSubtaskOrder(SubtaskConfig[] scoped, JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() != scoped.Length || scoped.Length < 2
            || scoped.Length > 128) return null;
        var matches = ids.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? FindExact(scoped, value.GetString(), step => step.Id) : null).ToArray();
        return matches.All(step => step is not null) && matches.Distinct().Count() == scoped.Length
            ? matches.Select(step => step!).ToArray() : null;
    }

    internal static T? FindExact<T>(IEnumerable<T> items, string? id, Func<T, string?> key) where T : class
        => IsToken(id) &&
           items.Where(x => string.Equals(key(x), id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var one]
           && key(one) == id ? one : null;

    internal static TaskConfig[]? ValidateTaskOrder(TaskConfig[] scoped, JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() != scoped.Length || scoped.Length < 2
            || scoped.Length > 128) return null;
        var matches = ids.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? FindExact(scoped, value.GetString(), t => t.McpTaskId) : null).ToArray();
        return matches.All(t => t is not null) && matches.Distinct().Count() == scoped.Length
            ? matches.Select(t => t!).ToArray() : null;
    }
}
