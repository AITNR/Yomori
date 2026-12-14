// -*- coding: utf-8 -*-
// stats / shot 的落盘（P5）。
//
// 归属（决策 10）：**代理不写任何桥文件**，这两类数据由主控在收到帧时写。
// 为什么不是代理写：目标会话里那份代理副本在 Program Files 下、又常是别的账户，
// 主控既不知道它落在哪个槽，也不该去翻对方的磁盘。
//
// 落点刻意沿用桥目录：
//   · `stats.json` 是「耗时统计」页现成的数据源（StatsSourcePlanner 的 Bridge 来源），
//     换一处写就要同时改读取方与「打开桥目录」入口，收益为零；
//   · 截图落 `screenshots\`，和「打开桥目录」同一个地方，用户不用记第二条路径。
//
// 所有写入都不得把主控带崩：统计/截图是副产品，失败只写日志。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Yomori.Models;

namespace Yomori.Services;

public static class AgentArtifactSink
{
    /// <summary>截图的落盘子目录名（桥目录下）。</summary>
    public const string ShotDirName = "screenshots";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    internal readonly record struct StatsPublication(bool SnapshotWritten, bool RunWritten)
    {
        internal bool HasVisibleChanges => SnapshotWritten || RunWritten;
    }

    /// <summary>发布统计快照，并独立保存执行明细和原始帧。返回快照的发布结果。</summary>
    public static bool SaveStats(string bridgeDir, StatsFrame frame, Action<string>? log = null) =>
        PublishStats(bridgeDir, frame, log).SnapshotWritten;

    internal static StatsPublication PublishStats(string bridgeDir, StatsFrame frame, Action<string>? log = null)
    {
        if (frame is null || string.IsNullOrWhiteSpace(bridgeDir))
        {
            FailureLog.Write("agent-artifact.stats-destination-unavailable", correlation: frame?.Id);
            return default;
        }

        var runWritten = false;
        if (frame.Runs is { Count: > 0 } runs)
        {
            if (string.IsNullOrWhiteSpace(frame.Id))
                FailureLog.Write("agent-artifact.run-details-missing-command", observations: runs.Count);
            else
            {
                runWritten = RuntimeStatsTimeline.SaveBridgeRun(bridgeDir, frame.Id, runs);
                if (runWritten)
                    FailureLog.Write("agent-artifact.run-written", correlation: frame.Id, observations: runs.Count, level: FailureLog.Level.Info);
                else
                    Log(log, "agent-artifact.stats-log-callback", frame.Id, $"耗时执行明细写入失败，诊断编号 {frame.Id}。");
            }
        }

        var snapshotWritten = SaveSnapshot(bridgeDir, frame, log);
        if (frame.Records is { Count: > 0 } || frame.Runs is { Count: > 0 }) ArchiveStats(bridgeDir, frame);
        else FailureLog.Write("agent-artifact.stats-frame-empty", correlation: frame.Id, level: FailureLog.Level.Warning);
        return new StatsPublication(snapshotWritten, runWritten);
    }

    private static bool SaveSnapshot(string bridgeDir, StatsFrame frame, Action<string>? log)
    {
        if (frame.Records is null)
        {
            FailureLog.Write("agent-artifact.stats-records-missing", correlation: frame.Id);
            return false;
        }

        try
        {
            var history = new Dictionary<string, RuntimeHistoryItem>(StringComparer.Ordinal);
            var invalid = 0;
            var duplicates = 0;
            foreach (var record in frame.Records)
            {
                if (record is null || record.Count < 0 || record.TotalSeconds < 0 || record.LastSeconds < 0 ||
                    record.AverageSeconds < 0 || !double.IsFinite(record.AverageSeconds))
                {
                    invalid++;
                    continue;
                }
                var name = string.IsNullOrWhiteSpace(record.Name) ? "未命名" : record.Name;
                if (history.ContainsKey(name)) duplicates++;
                history[name] = record.ToHistory();
            }

            if (invalid > 0) FailureLog.Write("agent-artifact.invalid-stats-records", correlation: frame.Id, observations: invalid);
            if (duplicates > 0) FailureLog.Write("agent-artifact.duplicate-stats-records", correlation: frame.Id,
                observations: duplicates, level: FailureLog.Level.Warning);
            if (history.Count == 0) return false;

            var bridge = RdpBridge.For(bridgeDir);
            if (!bridge.WriteStatsSnapshot(history, frame.Id))
            {
                Log(log, "agent-artifact.stats-log-callback", frame.Id, $"耗时统计快照写入失败，诊断编号 {frame.Id}。");
                return false;
            }

            FailureLog.Write("agent-artifact.stats-snapshot-written", correlation: frame.Id,
                observations: history.Count, level: FailureLog.Level.Info);
            Log(log, "agent-artifact.stats-log-callback", frame.Id, $"耗时统计已落盘（{history.Count} 个脚本）。");
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-artifact.write-stats", ex, frame.Id);
            Log(log, "agent-artifact.stats-log-callback", frame.Id, $"耗时统计快照处理失败，诊断编号 {frame.Id}。");
            return false;
        }
    }

    /// <summary>把一张超时截图写进桥目录的 <c>screenshots\</c>，返回文件路径。</summary>
    public static string? SaveShot(string bridgeDir, ShotFrame frame, Action<string>? log = null)
    {
        if (frame is null || string.IsNullOrWhiteSpace(bridgeDir))
        {
            FailureLog.Write("agent-artifact.shot-destination-unavailable", correlation: frame?.Id);
            return null;
        }
        if (string.IsNullOrEmpty(frame.Data))
        {
            FailureLog.Write("agent-artifact.shot-data-missing", correlation: frame.Id);
            return null;
        }

        var isLogError = frame.Stage == "log_error";
        var label = isLogError ? "日志报错截图" : "超时截图";
        void LogShot(string message) => Log(log, "agent-artifact.shot-log-callback", frame.Id, message);

        var stage = "decode-shot";
        try
        {
            var bytes = Convert.FromBase64String(frame.Data);
            // 协议上限放在这里再判一次：代理可能不是我们的实现，主控不能相信它守规矩。
            if (bytes.Length == 0 || bytes.Length > AgentProtocol.MaxShotLineBytes)
            {
                FailureLog.Write("agent-artifact.shot-invalid-length", correlation: frame.Id, code: bytes.Length);
                LogShot($"{label}丢弃：解码后长度无效（{bytes.Length} 字节）。");
                return null;
            }
            ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
            if (!bytes.AsSpan().StartsWith(signature))
            {
                FailureLog.Write("agent-artifact.shot-invalid-png", correlation: frame.Id, observations: bytes.Length);
                LogShot($"{label}丢弃：PNG 文件签名无效，诊断编号 {frame.Id}。");
                return null;
            }

            stage = "create-shot-directory";
            var directory = Path.Combine(bridgeDir, ShotDirName);
            Directory.CreateDirectory(directory);

            stage = "resolve-shot-path";
            var captureSuffix = isLogError ? "_" + Safe(frame.CaptureId, Guid.NewGuid().ToString("N")[..12]) : "";
            var fileName = $"{Safe(frame.Id, "shot")}_{Safe(frame.TaskName, "task")}{captureSuffix}" +
                           $"_{Safe(frame.Stage, "stage")}.png";
            var path = Path.Combine(directory, fileName);
            if (!ArtifactFileWriter.Publish(path, stream => stream.Write(bytes), "agent-shot", "png", frame.Id))
            {
                LogShot($"{label}保存失败，诊断编号 {frame.Id}。");
                return null;
            }
            LogShot($"{label}已保存：{path}（{frame.Width}x{frame.Height}）");
            return path;
        }
        catch (Exception ex)
        {
            FailureLog.Write($"agent-artifact.{stage}", ex, frame.Id);
            LogShot($"{label}处理失败（{ex.GetType().Name}），诊断编号 {frame.Id}。");
            return null;
        }
    }

    private static void ArchiveStats(string bridgeDir, StatsFrame frame)
    {
        try
        {
            Directory.CreateDirectory(bridgeDir);
            var path = Path.Combine(bridgeDir, $"stats-{Safe(frame.Id, "frame")}.ndjson");
            if (!ArtifactFileWriter.Publish(path, stream =>
                {
                    using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true);
                    writer.Write(AgentProtocol.Serialize(frame));
                    writer.Write('\n');
                }, "agent-artifact.stats-archive", "ndjson", frame.Id)) return;
            FailureLog.Write("agent-artifact.stats-archive-written", correlation: frame.Id, level: FailureLog.Level.Info);
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-artifact.stats-archive.prepare", error, frame.Id);
            return;
        }

        try
        {
            var files = new DirectoryInfo(bridgeDir).GetFiles("stats-*.ndjson");
            if (files.Length <= 20)
            {
                return;
            }

            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            for (var i = 0; i < files.Length - 20; i++)
            {
                try { files[i].Delete(); }
                catch (Exception ex) { FailureLog.Write("agent-artifact.prune-archive", ex, frame.Id); }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-artifact.enumerate-archives", ex, frame.Id);
        }
    }

    private static void Log(Action<string>? log, string operation, string? id, string message)
    {
        try { log?.Invoke(message); }
        catch (Exception error) { FailureLog.Write(operation, error, id); }
    }

    /// <summary>文件名安全化：只留字母数字、`_`、`-`，中文保留（NTFS 完全支持）。</summary>
    internal static string Safe(string? text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
        }

        var trimmed = builder.ToString().Trim('_');
        return trimmed.Length == 0 ? fallback : trimmed;
    }
}
