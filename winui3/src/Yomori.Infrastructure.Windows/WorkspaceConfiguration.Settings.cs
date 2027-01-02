using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;
using Yomori.UseCases.Configuration;
using System.Security.Cryptography;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceConfiguration
{
    public bool LocalTaskNotices => _value.Rdp.NotifyLocalTaskDone;
    public System.Net.Http.HttpClient SettingsProbeClient() => UpdateService.NetworkClient(Network, allowAutoRedirect: false);

    public WindowPreferences Window
    {
        get
        {
            var w = _value.Window;
            return WithWindowPlacement(new(w.CloseAction, _value.HomeBannerPath, w.SidebarCollapsed, w.X, w.Y, w.Width, w.Height,
                w.Maximized, _value.Backdrop, _value.BackdropOpacity, w.SurfaceMainChannel, w.SurfaceLayoutMode,
                new(w.SurfaceLayoutRatios), w.SurfaceSlotOrder.ToArray(), w.ChannelEventsWidth, w.NavPaneCollapsed));
        }
    }

    public UiPreferences Preferences
    {
        get
        {
            var v = _value;
            var r = v.Rdp;
            return new(v.ShutdownAfterDone, v.EnableTimeoutScreenshot, v.EnableLogErrorScreenshot, v.TrimWorkingSetOnIdle,
                r.NotifyLocalTaskDone, r.AudioEnabled, r.GfxEnabled, v.ShutdownDelaySeconds, v.ExternalLogKeepFiles,
                r.ConnectTimeoutSeconds, r.ClientMode, r.RenderBackend, r.DecodeBackend, v.UpdateCheckMode,
                v.UpdateProxyMode, UpdateProxyModes.TryParse(v.UpdateProxyUrl, out var proxy) ? proxy.Authority : "",
                SafePrefix(v.RdpAccelerationPrefix) ? v.RdpAccelerationPrefix : "", v.DeveloperMode, v.ShowEmbeddedRdpFps,
                r.AutoReturnToControllerSession, r.LowChromaAvc444, r.ChannelPasswordNeverExpires,
                r.UuSessionFixEnabled, v.McpPort, v.McpWindowVideoEnabled, v.McpWindowVideoFps);
        }
    }

    private static bool SafePrefix(string value) => value.Length == 0 || (value.Length <= 120 &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && !value.Any(char.IsControl));

    private static WindowPreferences ParseWindow(string? json)
    {
        static bool Key(string? text) => text is { Length: <= 160 } && !text.Any(char.IsControl);
        if (json is not { Length: > 0 and <= 12000 } || JsonSerializer.Deserialize<WindowPreferences>(json, new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }) is not { } w ||
            w.CloseAction != WindowConfig.NormalizeCloseAction(w.CloseAction) || w.Backdrop != WindowBackdrops.Normalize(w.Backdrop) ||
            w.BackdropOpacity is < 0 or > 100 || !ValidPlacement(w.X, w.Y, w.Width, w.Height) || w.ChannelEventsWidth is < 0 or > 65535 ||
            w.SurfaceLayoutMode != WindowConfig.NormalizeSurfaceLayoutMode(w.SurfaceLayoutMode) || !Key(w.SurfaceMainChannel) ||
            w.SurfaceSlotOrder is not { Length: <= 256 } || w.SurfaceSlotOrder.Any(k => !Key(k) || string.IsNullOrWhiteSpace(k)) ||
            w.SurfaceSlotOrder.Distinct(StringComparer.OrdinalIgnoreCase).Count() != w.SurfaceSlotOrder.Length ||
            w.SurfaceLayoutRatios is not { Count: <= 256 } || w.SurfaceLayoutRatios.Any(p => !Key(p.Key) || p.Value is < 0.05 or > 0.95) ||
            w.WallpaperPath is not { Length: <= 1024 } || w.WallpaperPath.Any(char.IsControl) ||
            (w.WallpaperPath.Length != 0 && (!Path.IsPathFullyQualified(w.WallpaperPath) || w.WallpaperPath.StartsWith('\\') ||
                w.WallpaperPath.StartsWith('/') || w.WallpaperPath.AsSpan(2).Contains(':') ||
                Path.GetExtension(w.WallpaperPath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp"))))
            throw new InvalidDataException("窗口位置、壁纸或布局无效。");
        return w;
    }

    private static void EditWindow(JsonObject root, WindowPreferences w)
    {
        root["home_banner"] = w.WallpaperPath;
        root["backdrop"] = w.Backdrop;
        root["backdrop_opacity"] = w.BackdropOpacity;
        var window = root["window"] ??= new JsonObject();
        window["sidebar_collapsed"] = w.SidebarCollapsed;
        window["nav_pane_collapsed"] = w.NavPaneCollapsed;
        window["channel_events_width"] = w.ChannelEventsWidth;
        window["close_action"] = w.CloseAction;
        window["surface_main_channel"] = w.SurfaceMainChannel;
        window["surface_layout_mode"] = w.SurfaceLayoutMode;
        window["surface_layout_ratios"] = JsonSerializer.SerializeToNode(w.SurfaceLayoutRatios);
        window["surface_slot_order"] = JsonSerializer.SerializeToNode(w.SurfaceSlotOrder);
    }

    // Back up only portable, non-secret settings. No accounts, command lines, paths, startup or grants.
    private sealed record PortableOptions([property: JsonRequired] bool SidebarCollapsed, [property: JsonRequired] bool NavPaneCollapsed,
        [property: JsonRequired] int ChannelEventsWidth, [property: JsonRequired] bool TaskNotices,
        [property: JsonRequired] bool LocalTaskNotices, [property: JsonRequired] bool ChannelNotices);
    private sealed record DisplayBackup(int Format, string Theme, string Backdrop, [property: JsonRequired] int Opacity,
        string CloseAction, string UpdateChannel, string UpdateCheck, int LogKeep, int Timeout,
        [property: JsonRequired] bool Audio, [property: JsonRequired] bool Gfx, PortableOptions? Options);
    private DisplayBackup SettingsBackupView(int format = 2)
    {
        var w = _value.Window;
        var r = _value.Rdp;
        return new(format, Theme, _value.Backdrop, _value.BackdropOpacity, w.CloseAction, UpdateChannel,
            _value.UpdateCheckMode, _value.ExternalLogKeepFiles, r.ConnectTimeoutSeconds, r.AudioEnabled, r.GfxEnabled,
            format == 1 ? null : new(w.SidebarCollapsed, w.NavPaneCollapsed, w.ChannelEventsWidth,
                TaskNotices, LocalTaskNotices, ChannelNotices));
    }
    private string SettingsBackupPath => Path.Combine(Path.GetDirectoryName(_manager.ConfigPath)!, "Yomori.preferences.json");
    public string SettingsBackup(bool export)
    {
        if (!export) return ReadSettingsBackup().Digest;
        WriteNewSettingsBackup(SettingsBackupPath);
        return "Yomori.preferences.json";
    }

    private void WriteNewSettingsBackup(string path)
    {
        Workspace.CheckPath(path);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(SettingsBackupView());
        _ = ParseBackup(bytes); // Never promise a rollback copy we cannot read back.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: false);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }
    private (DisplayBackup Data, string Digest) ReadSettingsBackup()
    {
        Workspace.CheckPath(SettingsBackupPath);
        using var input = new FileStream(SettingsBackupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 8192) throw new InvalidDataException();
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return (ParseBackup(bytes), Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static DisplayBackup ParseBackup(byte[] bytes)
    {
        // Check for duplicate keys before deserialization can discard the earlier value.
        var fields = new LegacyQueueSource("", bytes).ParseObject();
        var data = JsonSerializer.Deserialize<DisplayBackup>(bytes, new JsonSerializerOptions
            { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
        if (data == null || data.Format is not (1 or 2) ||
            (data.Format == 1 ? fields.ContainsKey(nameof(DisplayBackup.Options)) : data.Options == null) ||
            data.Options?.ChannelEventsWidth is < 0 or > 65535 || data.Theme is not ("light" or "dark" or "system") ||
            data.Backdrop != WindowBackdrops.Normalize(data.Backdrop) || data.Opacity is < 0 or > 100 ||
            data.CloseAction != WindowConfig.NormalizeCloseAction(data.CloseAction) ||
            data.UpdateChannel != UpdateChannels.Normalize(data.UpdateChannel) || data.UpdateCheck != UpdateCheckModes.Normalize(data.UpdateCheck) ||
            data.LogKeep is < 1 or > 365 || data.Timeout is < RdpConfig.MinConnectTimeout or > RdpConfig.MaxConnectTimeout)
            throw new InvalidDataException("偏好文件不完整或版本不支持。");
        return data;
    }

    private FileStream HoldImportLock()
    {
        try { return ChannelRemovalFiles.LockSettings(_manager.ConfigPath); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("配置正在使用或不可写，未导入偏好。");
        }
    }

    private void ImportSettings(Guid operation, string? digest)
    {
        using var settingsLock = HoldImportLock();
        var source = Capture();
        if (source.Digest != Version || ChannelRemovalFiles.Pending(_manager.ConfigPath))
            throw new InvalidOperationException("配置已变化，请刷新后再导入。");
        var root = source.ParseObject();
        if (LegacyQueueRetirement.HasLegacy(root)) throw new InvalidOperationException("请先完成旧队列迁移。");
        DisplayBackup backup;
        byte[] replacement;
        try
        {
            var selected = ReadSettingsBackup();
            if (selected.Digest != digest) throw new InvalidOperationException("偏好文件已变化，请重新核对。");
            backup = selected.Data;
            var window = root["window"] ??= new JsonObject();
            var remote = root["rdp"] ??= new JsonObject();
            root["theme"] = backup.Theme;
            root["backdrop"] = backup.Backdrop;
            root["backdrop_opacity"] = backup.Opacity;
            window["close_action"] = backup.CloseAction;
            root["update_channel"] = backup.UpdateChannel;
            root["update_check_mode"] = backup.UpdateCheck;
            root["external_log_keep_files"] = backup.LogKeep;
            remote["connect_timeout_seconds"] = backup.Timeout;
            remote["audio_enabled"] = backup.Audio;
            remote["gfx_enabled"] = backup.Gfx;
            if (backup.Options is { } options)
            {
                window["sidebar_collapsed"] = options.SidebarCollapsed;
                window["nav_pane_collapsed"] = options.NavPaneCollapsed;
                window["channel_events_width"] = options.ChannelEventsWidth;
                remote["notify_on_task_done"] = options.TaskNotices;
                remote["notify_local_task_done"] = options.LocalTaskNotices;
                remote["notify_on_channel_done"] = options.ChannelNotices;
            }
            replacement = JsonSerializer.SerializeToUtf8Bytes(root);
            WriteNewSettingsBackup(SettingsBackupPath + ".before-" + operation.ToString("N"));
            LegacyQueueSource.AtomicWrite(_manager.ConfigPath, replacement, source.IsCurrent);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            if (!source.IsCurrent()) throw new IOException("无法核对当前配置。");
            throw new InvalidOperationException("未导入偏好，请检查文件内容、备份目录和可用空间。");
        }

        // Roll back only our own replacement, while still holding the writer lock. Never persist a full config backup.
        var published = new LegacyQueueSource(_manager.ConfigPath, replacement);
        try
        {
            Reload();
            if (Version != published.Digest || SettingsBackupView(backup.Format) != backup) throw new InvalidDataException();
        }
        catch
        {
            try
            {
                LegacyQueueSource.AtomicWrite(_manager.ConfigPath, source.Bytes!, published.IsCurrent);
                Reload();
                if (Version != source.Digest) throw new IOException();
            }
            catch { throw new IOException("无法确认偏好恢复结果，请核对配置和导入前副本。"); }
            throw new InvalidOperationException("导入后核对失败，已恢复导入前的配置。");
        }
    }

    public IReadOnlyList<RdpChannel> SettingsAccounts() => _value.Rdp.Channels.ToArray();
    public void SavePasswordPreference(bool enabled) => EditSettings("channel_password_never_expires", null, enabled);
    public bool SaveProxyAddress(ProxyAddress? address, string correlation, ProxyApproval approval) =>
        PublishProxy(address, correlation, approval);

    private void EditSettings(string? key, string? name, bool? enabled)
    {
        using (key == "window-layout" ? HoldWindowLock() : ChannelRemovalFiles.LockSettings(_manager.ConfigPath))
        {
            var source = Capture();
            if (source.Digest != Version || ChannelRemovalFiles.Pending(_manager.ConfigPath))
                throw new IOException("设置已改变，请刷新后重新核对。");
            var root = source.ParseObject();
            if (LegacyQueueRetirement.HasLegacy(root)) throw new IOException("旧队列尚未迁移。");
            if (key == "window-layout" && enabled.HasValue) throw new InvalidOperationException("窗口偏好参数无效。");
            if (enabled.HasValue && name != null) throw new InvalidDataException("设置值重复。");
            JsonNode Remote() => root["rdp"] ??= new JsonObject();
            int Number(int min, int max) => int.TryParse(name, out var n) && n >= min && n <= max ? n :
                throw new InvalidDataException("设置数值超出范围。");
            switch (key)
            {
                case "window-layout":
                    if (SaveWindowEdit(root, name)) return;
                    break;
                case "shutdown-delay": root["shutdown_delay_seconds"] = Number(0, 86400); break;
                case "external-log-keep": root["external_log_keep_files"] = Number(1, 365); break;
                case "connect-timeout": Remote()["connect_timeout_seconds"] = Number(RdpConfig.MinConnectTimeout, RdpConfig.MaxConnectTimeout); break;
                case "mcp-port": root["mcp_port"] = Number(1024, 65535); break;
                case "video-fps": root["mcp_window_video_fps"] = Number(1, 60); break;
                case "client-mode" when name == ClientModes.Normalize(name):
                    Remote()["client_mode"] = name;
                    Remote()["render_backend"] = ClientModes.ResolveRenderBackend(name, _value.Rdp.RenderBackend);
                    break;
                case "render" when name == RenderBackends.Normalize(name): Remote()["render_backend"] = name; break;
                case "decode" when name == DecodeBackends.Normalize(name): Remote()["decode_backend"] = name; break;
                case "update-check-mode" when name == UpdateCheckModes.Normalize(name): root["update_check_mode"] = name; break;
                case "update-proxy-mode" when name == UpdateProxyModes.Normalize(name): root["update_proxy_mode"] = name; break;
                case "update-proxy-url": throw new InvalidOperationException("请从本机网络代理设置确认地址和凭据。");
                case "rdp-prefix" when name != null && SafePrefix(name): root["rdp_accel_prefix"] = name; break;
                case "telemetry" when enabled.HasValue:
                    foreach (var old in new[] { "telemetry_enabled", "telemetry_script_logs", "telemetry_consented" }) root.Remove(old);
                    root["telemetry_upload_enabled"] = enabled.Value; break;
                case "shutdown_after_done" or "enable_timeout_screenshot" or "enable_log_error_screenshot" or
                     "trim_working_set_on_idle" or "developer_mode" or "show_embedded_rdp_fps" or "mcp_window_video_enabled" when enabled.HasValue:
                    root[key] = enabled.Value; break;
                case "notify_local_task_done" or "audio_enabled" or "gfx_enabled" or "low_chroma_avc444" or
                     "auto_return_to_controller_session" or "channel_password_never_expires" when enabled.HasValue:
                    Remote()[key] = enabled.Value; break;
                default: throw new InvalidOperationException("设置名称或值无效。");
            }
            LegacyQueueSource.AtomicWrite(_manager.ConfigPath, JsonSerializer.SerializeToUtf8Bytes(root), source.IsCurrent);
            if (key == "trim_working_set_on_idle" && enabled == false) CancelWorkingSetTrim();
        }
        Reload();
    }
}
