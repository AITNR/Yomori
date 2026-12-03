// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Services;

/// <summary>
/// 首次启动初始化向导的完成标记（<c>init-wizard.json</c>）。
///
/// <para>为什么不用 <see cref="ConfigManager.WasCreated"/>（config.json 是否存在）：
/// 部署/安装路径可能在向导之前生成 config.json，会吞掉弹窗；而向导中途强退时
/// config.json 已落盘，下次也不再弹 —— 都与「不可跳过」冲突。独立状态文件只在
/// 向导真正走到「完成」时才写，强退或失败都不写，下次启动重来。</para>
///
/// <para>本文件是纯 .NET，不引用任何 Microsoft.UI.Xaml 类型，冒烟可直接链入。</para>
/// </summary>
public sealed class InitWizardState
{
    /// <summary>状态文件里 <c>version</c> 字段的当前值。结构变更时 +1，老文件视为待完成。</summary>
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public InitWizardState(string statePath)
    {
        StatePath = statePath;
    }

    public string StatePath { get; }

    /// <summary>是否需要弹初始化向导：文件缺失 / 读不出来 / 版本不符 / completed != true。</summary>
    public bool IsPending()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return true;
            }

            var json = File.ReadAllText(StatePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return true;
            }

            var data = JsonSerializer.Deserialize<InitWizardStateData>(json, DeserializeOptions);
            return data is null || data.Version != CurrentVersion || data.Completed != true;
        }
        catch
        {
            // 读不出来 = 状态不可信 = 宁可再弹一次，不能放过初始化
            return true;
        }
    }

    /// <summary>
    /// 写完成标记。成功返回 true；写失败返回 false（调用方据此提示，但不阻塞导航）。
    /// </summary>
    /// <remarks>
    /// 先写同目录临时文件再原子替换：中途掉电不会留下半截 JSON 被下次 IsPending 误读成完成。
    /// 目录不存在时创建，但创建失败要如实返回 false，不能吞掉。
    /// </remarks>
    public bool MarkCompleted(DateTimeOffset finishedAt)
    {
        try
        {
            var dir = Path.GetDirectoryName(StatePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var data = new InitWizardStateData
            {
                Version = CurrentVersion,
                Completed = true,
                FinishedAt = finishedAt.ToString("O"),
            };
            var json = JsonSerializer.Serialize(data, SerializeOptions);
            var temp = StatePath + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, StatePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>只读回读字段，供冒烟断言往返一致。</summary>
    public InitWizardStateData? Read()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return null;
            }

            var json = File.ReadAllText(StatePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<InitWizardStateData>(json, DeserializeOptions);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>init-wizard.json 的数据形状（公开供冒烟断言往返）。</summary>
public sealed class InitWizardStateData
{
    [JsonPropertyName("version")]
    public int Version { get; set; }

    [JsonPropertyName("completed")]
    public bool Completed { get; set; }

    [JsonPropertyName("finishedAt")]
    public string? FinishedAt { get; set; }
}
