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
    private const int MaxStateBytes = 64 * 1024;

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
    public string DiagnosticId { get; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>是否需要弹初始化向导：文件缺失 / 读不出来 / 版本不符 / completed != true。</summary>
    public bool IsPending()
    {
        var data = Read();
        if (data is null) return true;
        if (data.Version != CurrentVersion)
        {
            FailureLog.Write("init-wizard.marker-version", correlation: DiagnosticId, code: data.Version,
                level: FailureLog.Level.Info);
            return true;
        }

        return !data.Completed;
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
        var stage = "init-wizard.marker-create-directory";
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(StatePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var data = new InitWizardStateData
            {
                Version = CurrentVersion,
                Completed = true,
                FinishedAt = finishedAt.ToString("O"),
            };
            stage = "init-wizard.marker-write";
            var temporary = $"{StatePath}.{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temp = temporary;
                JsonSerializer.Serialize(stream, data, SerializeOptions);
                stage = "init-wizard.marker-flush";
                stream.Flush(flushToDisk: true);
            }

            stage = "init-wizard.marker-publish";
            File.Move(temporary, StatePath, overwrite: true);
            temp = null;
            FailureLog.Write("init-wizard.marker-completed", correlation: DiagnosticId, level: FailureLog.Level.Info);
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, DiagnosticId);
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (DirectoryNotFoundException) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.init-wizard-state.mark-completed.8faf3009", handledRoute: true);
                }
                catch (Exception error) { FailureLog.Write("init-wizard.marker-delete-temp", error, DiagnosticId); }
            }
        }
    }

    /// <summary>只读回读字段，供冒烟断言往返一致。</summary>
    public InitWizardStateData? Read()
    {
        try
        {
            using var input = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = input.Length;
            if (length > MaxStateBytes)
            {
                FailureLog.Write("init-wizard.marker-too-large", correlation: DiagnosticId, code: MaxStateBytes,
                    level: FailureLog.Level.Warning);
                return null;
            }

            var bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            using var text = new StreamReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
            var json = text.ReadToEnd();
            if (!string.IsNullOrWhiteSpace(json) &&
                JsonSerializer.Deserialize<InitWizardStateData>(json, DeserializeOptions) is { } data)
                return data;
            FailureLog.Write("init-wizard.marker-empty", correlation: DiagnosticId, level: FailureLog.Level.Warning);
            return null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.init-wizard-state.read.1a50237a", handledRoute: true);
            return null;
        }
        catch (Exception error)
        {
            FailureLog.Write(error is JsonException ? "init-wizard.marker-json" : "init-wizard.marker-read", error,
                DiagnosticId, level: FailureLog.Level.Warning);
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
