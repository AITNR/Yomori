// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Yomori.Helpers;

namespace Yomori.Services;

public sealed class RuntimeRecord
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int TaskIndex { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long StallObservedMs { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int StallThresholdSeconds { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int StallStableTiles { get; set; }
    public string SessionId { get; set; } = string.Empty;

    public string Time { get; set; } = string.Empty;

    public string TaskName { get; set; } = string.Empty;

    public long ElapsedSeconds { get; set; }

    public string ElapsedText { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string WaitMode { get; set; } = string.Empty;
}

public sealed class RuntimeHistoryItem
{
    public int Count { get; set; }

    public long TotalSeconds { get; set; }

    public double AverageSeconds { get; set; }

    public string AverageText { get; set; } = string.Empty;

    public long LastSeconds { get; set; }

    public string LastText { get; set; } = string.Empty;

    public string LastTime { get; set; } = string.Empty;
}

/// <summary>记录每次执行耗时，并按脚本名称维护历史平均值。</summary>
public sealed class RuntimeStatsManager
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _lock = new();
    private readonly List<RuntimeRecord> _records = new();

    public RuntimeStatsManager(string statsDir)
    {
        StatsDir = statsDir;
        Directory.CreateDirectory(StatsDir);
        HistoryPath = Path.Combine(StatsDir, "runtime_history.json");
        SummaryPath = Path.Combine(StatsDir, "runtime_summary.json");
        SessionId = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
    }

    public string StatsDir { get; }

    public string HistoryPath { get; }

    public string SummaryPath { get; }

    public string SessionId { get; }

    public void AddRecord(string taskName, long elapsedSeconds, string status, string waitMode)
    {
        var elapsed = Math.Max(0, elapsedSeconds);
        lock (_lock)
        {
            _records.Add(new RuntimeRecord
            {
                SessionId = SessionId,
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                TaskName = taskName,
                ElapsedSeconds = elapsed,
                ElapsedText = FormatHelper.FormatSeconds(elapsed),
                Status = status,
                WaitMode = waitMode,
            });
        }
    }

    /// <summary>保存本次会话的 json / csv，并更新历史平均值。</summary>
    public List<string> SaveSession() => SaveSession(null);

    internal List<string> SaveSession(string? correlation)
    {
        List<RuntimeRecord> records;
        lock (_lock)
        {
            records = new List<RuntimeRecord>(_records);
        }

        if (records.Count == 0)
        {
            return new List<string>();
        }

        correlation ??= Guid.NewGuid().ToString("N")[..12];
        var stage = "runtime-stats.write-session-json";
        try
        {
            var sessionJson = Path.Combine(StatsDir, $"session_{SessionId}.json");
            File.WriteAllText(sessionJson, JsonSerializer.Serialize(records, Options), new UTF8Encoding(false));

            stage = "runtime-stats.write-session-csv";
            var sessionCsv = Path.Combine(StatsDir, $"session_{SessionId}.csv");
            File.WriteAllText(sessionCsv, BuildSessionCsv(records), new UTF8Encoding(true));

            // Preserve unreadable history for repair. The session exports above still contain this run.
            stage = "runtime-stats.read-history-for-update";
            var history = ReadHistoryFileCore(HistoryPath, updating: true, correlation);
            stage = "runtime-stats.merge-history";
            MergeHistory(history, records);

            stage = "runtime-stats.write-history";
            var serialized = JsonSerializer.Serialize(history, Options);
            File.WriteAllText(HistoryPath, serialized, new UTF8Encoding(false));
            stage = "runtime-stats.write-summary";
            File.WriteAllText(SummaryPath, serialized, new UTF8Encoding(false));

            return new List<string> { sessionJson, sessionCsv, HistoryPath, SummaryPath };
        }
        catch (Exception error) when (stage != "runtime-stats.read-history-for-update")
        {
            FailureLog.Write(stage, error, correlation, observations: records.Count);
            throw;
        }
    }

    private static string BuildSessionCsv(List<RuntimeRecord> records)
    {
        var csv = new StringBuilder();
        csv.AppendLine("session_id,time,task_name,elapsed_seconds,elapsed_text,status,wait_mode");
        foreach (var record in records)
        {
            csv.AppendLine(string.Join(",", new[]
            {
                Escape(record.SessionId),
                Escape(record.Time),
                Escape(record.TaskName),
                record.ElapsedSeconds.ToString(CultureInfo.InvariantCulture),
                Escape(record.ElapsedText),
                Escape(record.Status),
                Escape(record.WaitMode),
            }));
        }

        return csv.ToString();
    }

    private static void MergeHistory(Dictionary<string, RuntimeHistoryItem> history, List<RuntimeRecord> records)
    {
        foreach (var record in records)
        {
            var name = string.IsNullOrWhiteSpace(record.TaskName) ? "未命名" : record.TaskName;
            if (!history.TryGetValue(name, out var item))
            {
                item = new RuntimeHistoryItem();
            }

            item.Count = checked(item.Count + 1);
            item.TotalSeconds = checked(item.TotalSeconds + record.ElapsedSeconds);
            item.AverageSeconds = Math.Round(item.TotalSeconds / (double)Math.Max(1, item.Count), 2);
            item.AverageText = FormatHelper.FormatSeconds((long)item.AverageSeconds);
            item.LastSeconds = record.ElapsedSeconds;
            item.LastText = FormatHelper.FormatSeconds(record.ElapsedSeconds);
            item.LastTime = record.Time;
            history[name] = item;
        }
    }

    public Dictionary<string, RuntimeHistoryItem> LoadHistory() => LoadHistory(null);

    internal Dictionary<string, RuntimeHistoryItem> LoadHistory(string? correlation) => ReadHistoryFile(HistoryPath, correlation);

    /// <summary>
    /// 读任意一份历史统计文件，读不到（不存在 / 空 / 坏 JSON）就给空字典。
    ///
    /// 抽成静态是为了让主控端能读**别人的**统计目录：会话通道里的任务是代理在跑，
    /// 统计落在代理副本的 runtime_stats\&lt;账户&gt; 下，主控端要汇总展示就得按路径去读，
    /// 而不是只能读自己那个 RuntimeStatsManager 实例（它还会顺手建目录，不适合拿来做探测）。
    /// </summary>
    public static Dictionary<string, RuntimeHistoryItem> ReadHistoryFile(string path) =>
        ReadHistoryFile(path, null);

    internal static Dictionary<string, RuntimeHistoryItem> ReadHistoryFile(string path, string? correlation) =>
        ReadHistoryFileCore(path, updating: false, correlation);

    private static Dictionary<string, RuntimeHistoryItem> ReadHistoryFileCore(string path, bool updating, string? correlation)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new Dictionary<string, RuntimeHistoryItem>();
        }

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var history = JsonSerializer.Deserialize<Dictionary<string, RuntimeHistoryItem>>(text, Options);
            if (history is null) throw new InvalidDataException("Runtime history must contain a statistics object.");
            var invalid = history.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray();
            if (invalid.Length > 0)
            {
                if (updating) throw new InvalidDataException("Runtime history contains a missing task record.");
                FailureLog.Write("runtime-stats.invalid-history-rows", correlation: correlation,
                    level: FailureLog.Level.Warning, observations: invalid.Length);
                foreach (var key in invalid) history.Remove(key);
            }
            return history;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.runtime-stats-manager.read-history-file-c.11105847", handledRoute: true);
            return new Dictionary<string, RuntimeHistoryItem>();
        }
        catch (Exception error)
        {
            FailureLog.Write(updating ? "runtime-stats.read-history-for-update" : "runtime-stats.read-history", error, correlation);
            if (updating) throw;
            return new Dictionary<string, RuntimeHistoryItem>();
        }
    }

    private static string Escape(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}
