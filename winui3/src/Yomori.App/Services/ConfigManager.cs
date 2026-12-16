// -*- coding: utf-8 -*-
using System;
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

    internal AppConfig LoadExisting(string? correlation = null) => LoadCore(correlation ?? Guid.NewGuid().ToString("N"), recover: false);

    private AppConfig LoadCore(string correlation, bool recover)
    {
        byte[] snapshot;
        try { snapshot = File.ReadAllBytes(ConfigPath); }
        catch (Exception error) when (recover && error is (FileNotFoundException or DirectoryNotFoundException))
        {
            var created = CreateDefaultConfig();
            try { SaveCore(created, correlation, overwrite: false); }
            catch (IOException collision) when (IsFileCollision(collision)) { return LoadCore(correlation, recover: false); }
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
            var normalized = NormalizeLegacyKeys(json, correlation);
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
            SaveCore(fallback, correlation, expected: snapshot);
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
        config.McpAllowControl = true;
        try
        {
            SaveCore(config, correlation: null, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Save(AppConfig config, string? correlation = null) => SaveCore(config, correlation);

    private void SaveCore(AppConfig config, string? correlation, bool overwrite = true, byte[]? expected = null)
    {
        var attempt = Guid.NewGuid().ToString("N");
        var id = correlation ?? attempt;
        var stage = "config.prepare-save";
        var temp = $"{ConfigPath}.{attempt}.tmp";
        var tempCreated = false;
        try
        {
            var directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            config.Sanitize();
            StripExportSecrets(config);

            // Each attempt owns its temporary file. Publish only after writing the whole JSON.
            stage = "config.write-temporary";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tempCreated = true;
                JsonSerializer.Serialize(file, config, SerializeOptions);
            }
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
    private static string NormalizeLegacyKeys(string json, string correlation)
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
            var upload = obj.LastOrDefault(property => property.Key.Equals(uploadKey, StringComparison.OrdinalIgnoreCase));
            if (upload.Key is null)
            {
                // 旧版只同意统计时，不能把同意扩大到脚本原始日志。
                obj[uploadKey] = ReadLegacyFlag("telemetry_enabled") && ReadLegacyFlag("telemetry_script_logs")
                    && ReadLegacyFlag("telemetry_consented");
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

            bool ReadLegacyFlag(string key) =>
                obj.LastOrDefault(property => property.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is JsonValue flag
                && flag.TryGetValue<bool>(out var enabled) && enabled;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            FailureLog.Write("config.normalize-legacy-keys", error, correlation, level: FailureLog.Level.Warning);
            return json;
        }
    }
}
