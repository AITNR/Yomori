// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>config.json 读写。兼容 Python 版键名与历史遗留字段。</summary>
public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public ConfigManager(string configPath)
    {
        ConfigPath = configPath;
    }

    public string ConfigPath { get; }

    public AppConfig Load() => LoadCore(Guid.NewGuid().ToString("N"), recover: true);

    internal QueueUpgradeResult? StartupQueueUpgrade { get; private set; }

    private bool _reloadAfterQueueResolution;
    internal QueueUpgradeResult ResolveStartupQueue(QueueIdentityDecisions choices)
    {
        var result = LegacyQueueRetirement.Upgrade(ConfigPath, DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local), choices: choices);
        StartupQueueUpgrade = result;
        _reloadAfterQueueResolution = result.Complete;
        return result;
    }

    internal AppConfig LoadForWorkspace()
    {
        ChannelRemovalFiles.Recover(ConfigPath);
        StartupQueueUpgrade = LegacyQueueRetirement.Upgrade(ConfigPath, DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local));
        if (!StartupQueueUpgrade.Complete) throw new InvalidDataException("旧队列迁移未完成，已保留备份并停止工作区启动。");
        if (!File.Exists(ConfigPath))
        {
            var defaults = CreateDefaultConfig();
            defaults.LocalExecutionEnabled = true;
            defaults.Rdp.NotifyOnTaskDone = false;
            defaults.Rdp.NotifyOnChannelDone = false;
            SaveCore(defaults, null, overwrite: false);
        }
        return LoadExisting();
    }

    internal AppConfig LoadForStartup(bool initializationCompleted)
    {
        // Only the actual controller startup upgrades. Installer/RDP helper loads remain read-only.
        try { ChannelRemovalFiles.Recover(ConfigPath); StartupQueueUpgrade = LegacyQueueRetirement.Upgrade(ConfigPath, DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            FailureLog.Write("config.queue-upgrade-deferred", error, level: FailureLog.Level.Warning, localOnly: true);
            StartupQueueUpgrade = new(false, false, null, new[] { "备份、读取或回写未完成（" + error.GetType().Name + "）；请核对配置及 backups/calendar-import，再重试。" });
        }
        return LoadCore(Guid.NewGuid().ToString("N"), recover: true,
            defaultTelemetryUploadChoice: initializationCompleted ? true : null);
    }

    internal AppConfig LoadExisting(string? correlation = null) => LoadCore(correlation ?? Guid.NewGuid().ToString("N"), recover: false);

    private AppConfig LoadCore(string correlation, bool recover, bool? defaultTelemetryUploadChoice = false)
    {
        byte[] snapshot;
        try { snapshot = File.ReadAllBytes(ConfigPath); }
        catch (Exception error) when (recover && error is (FileNotFoundException or DirectoryNotFoundException))
        {
            var created = CreateDefaultConfig();
            try { SaveCore(created, correlation, overwrite: false); }
            catch (IOException collision) when (IsFileCollision(collision))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.config-manager.load-core.fc885c4d", handledRoute: true);
                return LoadCore(correlation, recover: false, defaultTelemetryUploadChoice: defaultTelemetryUploadChoice);
            }
            FailureLog.Write("config.created-default", correlation: correlation, level: FailureLog.Level.Info);
            return created;
        }
        catch (Exception error)
        {
            FailureLog.Write("config.read", error, correlation);
            throw;
        }

        AppConfig config;
        try
        {
            using var reader = new StreamReader(new MemoryStream(snapshot, writable: false), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = reader.ReadToEnd();
            var normalized = NormalizeLegacyKeys(json, correlation, defaultTelemetryUploadChoice);
            config = JsonSerializer.Deserialize<AppConfig>(normalized, DeserializeOptions)
                ?? throw new InvalidDataException("config.json 顶层结构不是对象");
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            FailureLog.Write("config.load-invalid", error, correlation);
            if (!recover) throw;
            try
            {
                PreserveInvalidSnapshot(snapshot, correlation);
            }
            catch (Exception backupError)
            {
                FailureLog.Write("config.backup-invalid", backupError, correlation);
                throw new IOException("无法备份损坏的配置，已保留原文件。", backupError);
            }

            var fallback = CreateDefaultConfig();
            // A corrupt file can still contain the only legacy queue. Never replace it by empty defaults.
            FailureLog.Write("config.default-after-backup", correlation: correlation, level: FailureLog.Level.Warning);
            return fallback;
        }
        catch (Exception error)
        {
            FailureLog.Write("config.decode-or-parse", error, correlation);
            throw;
        }
        try
        {
            config.Sanitize();
            return config;
        }
        catch (Exception error)
        {
            FailureLog.Write("config.apply-loaded", error, correlation);
            throw;
        }
    }

    // Compatibility projection is strictly in-memory, after the exact source bytes
    // have been backed up and validated. Never call Load/Save on the original here.
    internal static HistoricalQueue ProjectHistoricalQueue(JsonObject source)
    {
        var json = NormalizeLegacyKeys(source.ToJsonString(), "queue-upgrade", null);
        var config = JsonSerializer.Deserialize<AppConfig>(json, DeserializeOptions)
            ?? throw new InvalidDataException("无法读取旧配置。");
        var normalized = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject();
        var tasks = normalized["tasks"]?.Deserialize<List<TaskConfig>>(DeserializeOptions) ?? new();
        var autoStart = normalized["auto_start_tasks"]?.GetValue<bool>() ?? false;
        return HistoricalQueue.Create(config, tasks, autoStart);
    }

    private static bool IsFileCollision(IOException error) =>
        error.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7);

    private void PreserveInvalidSnapshot(byte[] snapshot, string correlation)
    {
        var backup = Path.ChangeExtension(ConfigPath, ".broken.json");
        FileStream stream;
        try { stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException error) when (IsFileCollision(error))
        {
            FailureLog.Write("config.backup-name-in-use", error, correlation, level: FailureLog.Level.Info);
            backup = Path.ChangeExtension(ConfigPath, $".broken-{correlation}.json");
            stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        try
        {
            using (stream)
            {
                stream.Write(snapshot);
                stream.Flush(flushToDisk: true);
            }
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.config-manager.preserve-invalid-sn.14bc27fd", handledRoute: true);
            try { File.Delete(backup); }
            catch (Exception error) { FailureLog.Write("config.remove-incomplete-backup", error, correlation); }
            throw;
        }
    }

    // 从安装版配置提取出厂预设，仅在生成新配置时使用；
    // 不把目标账户、凭据、通道任务和本地任务带入 —— 新装就是干净的空任务表。
    private static AppConfig CreateDefaultConfig() => new()
    {
        Backdrop = WindowBackdrops.Acrylic,
        BackdropOpacity = 0,
        LocalExecutionEnabled = false,
        Rdp = new RdpConfig
        {
            AutoReturnToControllerSession = true,
        },
        Window = new WindowConfig
        {
            CloseAction = WindowConfig.CloseActionUi,
            ChannelEventsWidth = 311,
        },
    };

    // 只在安装器取得明确授权后调用。绝不 Load：损坏的旧文件也不能在这里修复或替换。
    internal bool TryInstallMcpDefaults()
    {
        if (Path.Exists(ConfigPath) || Path.Exists(Path.ChangeExtension(ConfigPath, ".broken.json"))
            || Path.Exists(ConfigPath + ".tmp")) return false;
        var config = CreateDefaultConfig();
        config.McpEnabled = true;
        try
        {
            SaveCore(config, correlation: null, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.config-manager.try-install-mcp-def.bacdf2c5", handledRoute: true);
            return false;
        }
    }

    public void Save(AppConfig config, string? correlation = null) => SaveCore(config, correlation);

    // An isolated UI edits only these preferences. Keep unknown fields from newer versions intact.
    internal void SaveWorkspacePreference(string version, string preference, AppConfig value)
    {
        using var held = ChannelRemovalFiles.LockSettings(ConfigPath);
        var source = LegacyQueueSource.Capture(ConfigPath);
        if (source.Digest != version || ChannelRemovalFiles.Pending(ConfigPath)) throw new IOException("工作区设置已改变。");
        var root = source.ParseObject();
        if (LegacyQueueRetirement.HasLegacy(root)) throw new IOException("旧队列尚未迁移。");
        switch (preference)
        {
            case "revoke-upload":
                foreach (var key in root.Select(p => p.Key).Where(k => k.Equals("telemetry_upload_enabled", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("telemetry_enabled", StringComparison.OrdinalIgnoreCase) || k.Equals("telemetry_script_logs", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("telemetry_consented", StringComparison.OrdinalIgnoreCase)).ToArray()) root.Remove(key);
                root["telemetry_upload_enabled"] = false;
                break;
            case "theme": root["theme"] = value.Theme; break;
            case "local": root["local_execution_enabled"] = value.LocalExecutionEnabled; break;
            case "auto-exit": root["auto_exit_after_done"] = value.AutoExitAfterDone; break;
            case "sky-enabled": case "sky-control": case "sky-external": case "sky-voice": case "sky-device": case "sky-engine":
                // Preserve unknown fields and the original device when changing unrelated switches.
                var section = root["skydive"] ?? root["skydrive"]?.DeepClone() ?? new JsonObject();
                if (section is not JsonObject sky) throw new IOException("Skydive 配置格式错误。");
                if (root["skydive"] == null) root["skydive"] = sky;
                root.Remove("skydrive");
                var settings = value.Skydive;
                if (preference == "sky-engine")
                {
                    sky["realtime_model"] = settings.RealtimeModel;
                    sky["reasoning_effort"] = settings.ReasoningEffort;
                }
                else if (preference == "sky-device") sky["microphone_id"] = settings.MicrophoneId;
                else
                {
                    sky["enabled"] = settings.Enabled;
                    sky["control_enabled"] = settings.ControlEnabled;
                    sky["external_enabled"] = settings.ExternalEnabled;
                    sky["voice_enabled"] = settings.VoiceEnabled;
                }
                break;
            case "script-mirror": root["prefer_mirrorchyan_for_scripts"] = value.PreferMirrorChyanForScripts; break;
            case "update-channel": root["update_channel"] = value.UpdateChannel; break;
            case "history-model": root["use_task_log_model_for_errors"] = value.UseTaskLogModelForErrors; break;
            case "log-model": root["use_imported_task_log_model"] = value.UseTaskLogModel; break;
            case "task-notices":
                root["rdp"] ??= new JsonObject();
                root["rdp"]!["notify_on_task_done"] = value.Rdp.NotifyOnTaskDone;
                break;
            case "channel-notices":
                root["rdp"] ??= new JsonObject();
                root["rdp"]!["notify_on_channel_done"] = value.Rdp.NotifyOnChannelDone;
                break;
            default: throw new ArgumentException(nameof(preference));
        }
        LegacyQueueSource.AtomicWrite(ConfigPath, JsonSerializer.SerializeToUtf8Bytes(root, SerializeOptions), source.IsCurrent);
    }

    // Sanitize rewrites nested collections. Isolate it from live editing references until publish.
    internal static AppConfig SnapshotForSave(AppConfig config) =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.SerializeToUtf8Bytes(config, SerializeOptions), DeserializeOptions)
        ?? throw new InvalidOperationException("无法创建配置保存副本。");

    private void SaveCore(AppConfig config, string? correlation, bool overwrite = true, byte[]? expected = null)
    {
        var attempt = Guid.NewGuid().ToString("N");
        var id = correlation ?? attempt;
        if (_reloadAfterQueueResolution) throw new InvalidOperationException("迁移已完成，请重启后再保存设置。");
        if (overwrite && StartupQueueUpgrade?.Complete == false) throw new InvalidOperationException("旧数据迁移或通道变更尚未完成，未保存设置。");
        var stage = "config.prepare-save";
        var temp = $"{ConfigPath}.{attempt}.tmp";
        var tempCreated = false;
        try
        {
            var directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using var configLock = ChannelRemovalFiles.LockSettings(ConfigPath);
            if (ChannelRemovalFiles.Pending(ConfigPath)) throw new IOException("通道变更待恢复，未覆盖设置。");
            var before = LegacyQueueSource.Capture(ConfigPath);
            if (before.Bytes is not null && overwrite)
            {
                var current = before.ParseObject();
                if (LegacyQueueRetirement.HasLegacy(current))
                    throw new IOException("旧队列尚未迁移；本次没有保存设置。请核对迁移提示及原始备份。");
            }
            config.Sanitize();
            StripExportSecrets(config);

            // Each attempt owns its temporary file. Publish only after writing the whole JSON.
            stage = "config.write-temporary";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tempCreated = true;
                var payload = JsonSerializer.SerializeToNode(config, SerializeOptions)!.AsObject();
                LegacyQueueRetirement.RemoveRetiredProperties(payload);
                JsonSerializer.Serialize(file, payload, SerializeOptions);
                file.Flush(true);
            }
            if (overwrite && !before.IsCurrent()) throw new IOException("主配置已由其他写入者更新；请重新加载。");
            if (expected is not null)
            {
                stage = "config.recheck-invalid-original";
                if (!File.ReadAllBytes(ConfigPath).AsSpan().SequenceEqual(expected))
                    throw new IOException("配置在备份期间已更改，请重新读取配置。");
            }
            stage = "config.replace";
            File.Move(temp, ConfigPath, overwrite);
            tempCreated = false;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, id);
            throw;
        }
        finally
        {
            if (tempCreated)
            {
                try { File.Delete(temp); }
                catch (Exception error) { FailureLog.Write("config.remove-temporary", error, id); }
            }
        }
    }

    /// <summary>剥掉只属于导出产物的字段（当前就是明文密码与导出说明块）。</summary>
    public static void StripExportSecrets(AppConfig config)
    {
        if (config.Rdp is { } rdp)
        {
            rdp.ExportPassword = string.Empty;
            foreach (var channel in rdp.Channels)
            {
                channel.ExportPassword = string.Empty;
            }
        }

        config.ExportOptions = null;
    }

    /// <summary>把历史配置键迁移到当前键名，保证旧配置文件可直接沿用。</summary>
    private static string NormalizeLegacyKeys(string json, string correlation, bool? defaultTelemetryUploadChoice)
    {
        try
        {
            var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (root is not JsonObject obj)
            {
                return json;
            }

            const string uploadKey = "telemetry_upload_enabled";
            var upload = FindProperty(uploadKey);
            if (upload.Key is null)
            {
                var legacyStats = FindProperty("telemetry_enabled");
                var legacyLogs = FindProperty("telemetry_script_logs");
                var legacyConsent = FindProperty("telemetry_consented");
                if (legacyStats.Key is not null || legacyLogs.Key is not null || legacyConsent.Key is not null)
                {
                    // 有旧选择时，沿用统计、脚本原始日志及同意状态的联合判定。
                    obj[uploadKey] = ReadLegacyFlag(legacyStats.Value) && ReadLegacyFlag(legacyLogs.Value)
                        && ReadLegacyFlag(legacyConsent.Value);
                }
                else if (defaultTelemetryUploadChoice is { } defaultChoice)
                {
                    obj[uploadKey] = defaultChoice;
                }
            }
            else if (upload.Value is { } choice &&
                     (choice is not JsonValue value || !value.TryGetValue<bool>(out _)))
            {
                obj[upload.Key] = false;
            }

            if (obj["tasks"] is JsonArray tasks)
            {
                foreach (var node in tasks)
                {
                    if (node is not JsonObject task)
                    {
                        continue;
                    }

                    if (task["window_keywords"] is null && task["game_window_keywords"] is not null)
                    {
                        task["window_keywords"] = task["game_window_keywords"]!.DeepClone();
                    }

                    if (task["launcher_process"] is null && task["start_process"] is not null)
                    {
                        task["launcher_process"] = task["start_process"]!.DeepClone();
                    }
                }
            }

            return root.ToJsonString();

            KeyValuePair<string, JsonNode?> FindProperty(string key) =>
                obj.LastOrDefault(property => property.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

            static bool ReadLegacyFlag(JsonNode? node) =>
                node is JsonValue flag && flag.TryGetValue<bool>(out var enabled) && enabled;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            FailureLog.Write("config.normalize-legacy-keys", error, correlation, level: FailureLog.Level.Warning);
            return json;
        }
    }
}
