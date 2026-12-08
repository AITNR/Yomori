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

    /// <summary>把一批统计记录合并成 <c>stats.json</c>，并把原始帧归档一份。</summary>
    public static bool SaveStats(string bridgeDir, StatsFrame frame, Action<string>? log = null)
    {
        if (frame is null || string.IsNullOrWhiteSpace(bridgeDir))
        {
            return false;
        }

        try
        {
            if (frame.Runs is { Count: > 0 } && !string.IsNullOrWhiteSpace(frame.Id))
            {
                try { RuntimeStatsTimeline.SaveBridgeRun(bridgeDir, frame.Id, frame.Runs); }
                catch (Exception ex) { log?.Invoke($"耗时执行明细写入失败：{ex.Message}"); }
            }

            var history = new Dictionary<string, RuntimeHistoryItem>(StringComparer.Ordinal);
            foreach (var record in frame.Records)
            {
                var name = string.IsNullOrWhiteSpace(record.Name) ? "未命名" : record.Name;
                history[name] = record.ToHistory();
            }

            if (history.Count == 0)
            {
                return false;
            }

            var bridge = RdpBridge.For(bridgeDir);
            if (!bridge.WriteStatsSnapshot(history))
            {
                log?.Invoke($"耗时统计写入失败（不影响任务结果）：{bridge.LastError}");
                return false;
            }

            // 归档原始帧：stats.json 是"最新一份"，被下一轮覆盖；出了统计口径问题要能回翻。
            // 只留最近 20 份，避免桥目录无限长。
            ArchiveFrame(bridgeDir, "stats", frame.Id, AgentProtocol.Serialize(frame));
            log?.Invoke($"耗时统计已落盘（{history.Count} 个脚本）。");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"耗时统计落盘失败（不影响任务结果）：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>把一张超时截图写进桥目录的 <c>screenshots\</c>，返回文件路径。</summary>
    public static string? SaveShot(string bridgeDir, ShotFrame frame, Action<string>? log = null)
    {
        if (frame is null || string.IsNullOrWhiteSpace(bridgeDir) || string.IsNullOrEmpty(frame.Data))
        {
            return null;
        }

        var isLogError = frame.Stage == "log_error";
        var label = isLogError ? "日志报错截图" : "超时截图";
        try
        {
            var bytes = Convert.FromBase64String(frame.Data);
            // 协议上限放在这里再判一次：代理可能不是我们的实现，主控不能相信它守规矩。
            if (bytes.Length == 0 || bytes.Length > AgentProtocol.MaxShotLineBytes)
            {
                log?.Invoke($"{label}丢弃：解码后 {bytes.Length} 字节，超出上限。");
                return null;
            }

            var directory = Path.Combine(bridgeDir, ShotDirName);
            Directory.CreateDirectory(directory);

            var captureSuffix = isLogError ? "_" + Safe(frame.CaptureId, Guid.NewGuid().ToString("N")[..12]) : "";
            var fileName = $"{Safe(frame.Id, "shot")}_{Safe(frame.TaskName, "task")}{captureSuffix}" +
                           $"_{Safe(frame.Stage, "stage")}.png";
            var path = Path.Combine(directory, fileName);
            File.WriteAllBytes(path, bytes);

            // 顺手记一条时间入文件头：截图本身没有时间戳，出问题时要能对上日志。
            log?.Invoke($"{label}已保存：{path}（{frame.Width}x{frame.Height}）");
            return path;
        }
        catch (Exception ex)
        {
            log?.Invoke($"{label}保存失败：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void ArchiveFrame(string bridgeDir, string kind, string id, string line)
    {
        try
        {
            var path = Path.Combine(bridgeDir, $"{kind}-{Safe(id, "frame")}.ndjson");
            File.WriteAllText(path, line + "\n", Utf8NoBom);

            var files = new DirectoryInfo(bridgeDir).GetFiles($"{kind}-*.ndjson");
            if (files.Length <= 20)
            {
                return;
            }

            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            for (var i = 0; i < files.Length - 20; i++)
            {
                try { files[i].Delete(); } catch { /* 忽略 */ }
            }
        }
        catch
        {
            // 归档失败不影响主流程
        }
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
