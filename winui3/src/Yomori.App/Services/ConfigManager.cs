// -*- coding: utf-8 -*-
using System;
using System.IO;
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

    public AppConfig Load()
    {
        if (!File.Exists(ConfigPath))
        {
            var created = CreateDefaultConfig();
            Save(created);
            return created;
        }

        try
        {
            var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            var normalized = NormalizeLegacyKeys(json);
            var config = JsonSerializer.Deserialize<AppConfig>(normalized, DeserializeOptions);
            if (config is null)
            {
                throw new InvalidDataException("config.json 顶层结构不是对象");
            }

            config.Sanitize();
            return config;
        }
        catch (Exception)
        {
            try
            {
                var backup = Path.ChangeExtension(ConfigPath, ".broken.json");
                File.Copy(ConfigPath, backup, overwrite: true);
            }
            catch
            {
                // 忽略备份失败
            }

            var fallback = CreateDefaultConfig();
            Save(fallback);
            return fallback;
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
            WriteConfig(config, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Save(AppConfig config) => WriteConfig(config, overwrite: true);

    private void WriteConfig(AppConfig config, bool overwrite)
    {
        var directory = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        config.Sanitize();

        // 最后一道保险：明文密码只允许出现在**导出文件**里。
        // 万一运行期的配置对象上还挂着 ExportPassword（比如刚从导出文件反序列化过来
        // 就被 Save 了），绝不能让它进 config.json —— 那会把"密码只存在凭据管理器"
        // 这条底线破掉。导入流程已经在 SaveImportedCredentials 里清过一遍，
        // 这里再兜一次底，代价只是两个字符串赋值。
        StripExportSecrets(config);

        var json = JsonSerializer.Serialize(config, SerializeOptions);

        // 先写临时文件再整体替换，不做原地覆盖。
        //
        // 自动保存把写盘频率从"用户点一次按钮"提高到"每次编辑停顿一次"：原地覆盖每多一次，
        // 就有多一次"写到一半被杀 / 断电"的机会，结果是一个半截 JSON —— 下次启动读不动，
        // 只能走 .broken.json 兜底并重置成默认配置，等于把用户的全部任务丢掉。
        // File.Move(overwrite) 在 Windows 上是 MoveFileEx(REPLACE_EXISTING)，替换是原子的：
        // 要么还是旧文件，要么就是完整的新文件。
        var temp = overwrite ? ConfigPath + ".tmp" : $"{ConfigPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, ConfigPath, overwrite);
        }
        catch
        {
            // 失败时把半截临时文件清掉（清不掉也不影响：下次写会覆盖它），原文件保持不动
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 忽略：删不掉临时文件不该掩盖真正的写盘失败
            }

            throw;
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
    private static string NormalizeLegacyKeys(string json)
    {
        try
        {
            var root = JsonNode.Parse(json);
            if (root is not JsonObject obj)
            {
                return json;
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
        }
        catch
        {
            return json;
        }
    }
}
