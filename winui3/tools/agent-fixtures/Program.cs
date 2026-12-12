// -*- coding: utf-8 -*-
// 代理协议黄金样本生成器（P0）。
//
// 纪律：
//   1. payload（tasks[] / events[] / records[]）必须由**现有 C# 模型**序列化产出，不手写。
//   2. 协议信封按 docs/agent-protocol.md 手写 —— C# 侧 TCP 实现到 P0.5 才存在。
//   3. 时间、GUID、PID 全部取固定值，保证每次生成逐字节一致。
//   4. 唯一的例外是 command-legacy：老配置本来就不由当前模型产出，手写以保留历史形状。

using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yomori.Models;
using Yomori.Services;

internal static class Program
{
    private const string FixedTime = "2026-11-30T22:00:00.1234567+08:00";
    private const string FixedClock = "22:00:00";
    private const string CommandId = "a1b2c3d4e5f6";

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly JsonSerializerOptions Pretty = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private static int Main(string[] args)
    {
        var outDir = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "fixtures", "agent"));

        Directory.CreateDirectory(outDir);

        WriteAuthVectors(outDir);
        WriteHello(outDir);
        WriteCommands(outDir);
        WriteStatuses(outDir);
        WriteLogs(outDir);
        WriteLogErrorCapture(outDir);
        WriteStats(outDir);
        WriteShot(outDir);

        Console.WriteLine($"样本已生成：{outDir}");
        return 0;
    }

    private static Dictionary<string, object?> Envelope(string type, string id) => new()
    {
        ["type"] = type,
        ["id"] = id,
    };

    private static void WriteLine(string dir, string name, Dictionary<string, object?> message)
    {
        var text = JsonSerializer.Serialize(message, Compact) + "\n";
        File.WriteAllText(Path.Combine(dir, name), text, new UTF8Encoding(false));
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes);

    // ---------------------------------------------------------------- auth

    private static void WriteAuthVectors(string dir)
    {
        const string password = "Yomori-Agent-Vector-Password";
        const string salt = "yomori-agent-v1zdh";
        const string slug = "zdh";

        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(salt));
        var nonce = Enumerable.Range(0, 32).Select(i => (byte)(0x80 + i)).ToArray();
        var agentNonce = Enumerable.Range(0, 16).Select(i => (byte)(0x40 + i)).ToArray();
        var joined = nonce.Concat(agentNonce).ToArray();
        var mac = HMACSHA256.HashData(key, joined);

        var doc = new
        {
            purpose = "C# 与 Rust 的认证计算交叉验证；两边必须算出完全相同的 key 与 mac",
            slug,
            password,
            salt,
            key = B64(key),
            nonce = B64(nonce),
            agentNonce = B64(agentNonce),
            mac = B64(mac),
            formula = new
            {
                key = "HMAC-SHA256(UTF8(password), UTF8(salt))",
                salt = "\"yomori-agent-v1\" + slug",
                mac = "HMAC-SHA256(key, rawBytes(nonce) || rawBytes(agentNonce))",
                note = "参与运算的是 base64 解码后的原始字节，不是 base64 文本；顺序固定为 nonce 在前",
            },
        };

        File.WriteAllText(
            Path.Combine(dir, "auth-vectors.json"),
            JsonSerializer.Serialize(doc, Pretty) + "\n",
            new UTF8Encoding(false));
    }

    // ---------------------------------------------------------------- hello

    private static void WriteHello(string dir)
    {
        foreach (var impl in new[] { "dotnet", "rust" })
        {
            foreach (var high in new[] { true, false })
            {
                var integrity = high ? "high" : "medium";
                var version = impl == "rust" ? "3.0.0" : "2.4.1";
                var name = $"hello-{integrity}-{impl}.ndjson";

                var challenge = Envelope("challenge", "");
                challenge["nonce"] = B64(Enumerable.Range(0, 32).Select(i => (byte)(0xA0 + i)).ToArray());

                var auth = Envelope("auth", "");
                auth["mac"] = B64(Enumerable.Range(0, 32).Select(i => (byte)(0x10 + i)).ToArray());
                auth["agentNonce"] = B64(Enumerable.Range(0, 16).Select(i => (byte)(0x20 + i)).ToArray());

                var hello = Envelope("hello", "");
                hello["agentVersion"] = version;
                hello["impl"] = impl;
                hello["user"] = "zdh";
                hello["sessionId"] = 2;
                hello["integrity"] = integrity;
                hello["pid"] = 4321;
                hello["lastCommandId"] = "";
                hello["lastPhase"] = "";

                var ok = Envelope("hello_ok", "");
                ok["serverVersion"] = "3.0.0";
                ok["heartbeatSeconds"] = 10;

                WriteLine(dir, name, challenge);
                AppendLine(dir, name, auth);
                AppendLine(dir, name, hello);
                AppendLine(dir, name, ok);
            }
        }
    }

    private static void AppendLine(string dir, string name, Dictionary<string, object?> message)
    {
        File.AppendAllText(Path.Combine(dir, name), JsonSerializer.Serialize(message, Compact) + "\n", new UTF8Encoding(false));
    }

    // -------------------------------------------------------------- command

    private static TaskConfig Script(string name, int order, string path, string group = "")
    {
        return new TaskConfig
        {
            Enabled = true,
            Name = name,
            TaskKind = TaskKinds.Script,
            Order = order,
            ScriptPath = path,
            UseArgs = true,
            Args = "--autostart",
            WaitMode = WaitModes.ProcessName,
            WaitProcessName = Path.GetFileNameWithoutExtension(path) + ".exe",
            TimeoutMinutes = 10,
            TimeoutAction = TimeoutActions.KillAndContinue,
            ConcurrentGroup = group,
            ConcurrentPolicy = ConcurrentPolicies.WaitAll,
            ExternalLogEnabled = false,
        };
    }

    private static Dictionary<string, object?> Command(params TaskConfig[] tasks) => Command(false, tasks);

    private static Dictionary<string, object?> Command(bool modelCapture, params TaskConfig[] tasks)
    {
        var msg = Envelope("command", CommandId);
        msg["createdAt"] = FixedTime;
        msg["controllerUser"] = "AITNR";
        msg["tasks"] = tasks.ToList();
        msg["shutdownAfterDone"] = false;
        msg["shutdownDelaySeconds"] = 60;
        msg["enableTimeoutScreenshot"] = true;
        if (modelCapture) msg["enableModelLogErrorScreenshot"] = true;
        msg["preWaitDoneForOrder"] = 0;
        msg["notifyOnTaskDone"] = false;
        msg["notifyOnAllDone"] = false;
        return msg;
    }

    private static void WriteCommands(string dir)
    {
        WriteLine(dir, "command-minimal.ndjson", Command(
            Script("TRRAS 日常", 1, @"D:\TRRAS\TRRAS.exe")));

        WriteLine(dir, "command-model-log-capture.ndjson", Command(true));

        WriteLine(dir, "command-wait.ndjson", Command(
            new TaskConfig
            {
                Enabled = true,
                Name = "等待桌面就绪",
                TaskKind = TaskKinds.Wait,
                Order = 1,
                WaitSeconds = 30,
                WaitTiming = WaitTimings.AfterConnect,
                TimeoutMinutes = 0,
            },
            Script("TRRAS 日常", 2, @"D:\TRRAS\TRRAS.exe")));

        WriteLine(dir, "command-concurrent.ndjson", Command(
            Script("甲通道", 1, @"D:\A\A.exe", "g1"),
            Script("乙通道", 2, @"D:\B\B.exe", "g1"),
            new TaskConfig
            {
                Enabled = true,
                Name = "全部结束",
                TaskKind = TaskKinds.Finish,
                Order = 3,
                PostTaskAction = SessionFinishModes.Keep,
            }));

        WriteLine(dir, "command-finish.ndjson", Command(
            Script("TRRAS 日常", 1, @"D:\TRRAS\TRRAS.exe"),
            new TaskConfig
            {
                Enabled = true,
                Name = "结束并断开",
                TaskKind = TaskKinds.Finish,
                Order = 2,
                PostTaskAction = SessionFinishModes.Disconnect,
            }));

        // 唯一的例外：老配置不由当前模型产出，手写保留历史形状（没有 task_kind / wait_* / post_task_action）。
        var legacy = Command();
        legacy["tasks"] = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["enabled"] = true,
                ["name"] = "老任务",
                ["script_path"] = @"D:\Old\Old.exe",
                ["order"] = 1,
                ["timeout_minutes"] = 5,
                ["use_args"] = false,
                ["args"] = "",
                ["wait_mode"] = WaitModes.DirectProcess,
            },
        };
        WriteLine(dir, "command-legacy.ndjson", legacy);
    }

    // ---------------------------------------------------------------- status

    private static RdpTaskEvent Event(long seq, string kind, string message, int index, int total)
    {
        return new RdpTaskEvent
        {
            Seq = seq,
            Kind = kind,
            Time = FixedClock,
            TaskName = "TRRAS 日常",
            Message = message,
            Index = index,
            Total = total,
            ElapsedSeconds = 3,
            IsAbnormal = false,
        };
    }

    private static Dictionary<string, object?> Status(string phase, int progress, RdpTaskEvent[] events)
    {
        var msg = Envelope("status", CommandId);
        msg["agentUser"] = "zdh";
        msg["agentVersion"] = "3.0.0";
        msg["phase"] = phase;
        msg["statusText"] = phase switch
        {
            "idle" => "待命",
            "running" => "执行中",
            _ => "全部任务结束",
        };
        msg["currentTask"] = phase == "running" ? "TRRAS 日常" : "";
        msg["progress"] = progress;
        msg["total"] = 1;
        msg["elapsedSeconds"] = 3;
        msg["updatedAt"] = FixedTime;
        msg["machine"] = "YOMORI-TEST";
        msg["events"] = events.ToList();
        msg["liveLogProtocol"] = 1;
        msg["liveLogError"] = "";
        msg["candidateProcesses"] = new List<object>();
        return msg;
    }

    private static void WriteStatuses(string dir)
    {
        WriteLine(dir, "status-idle.ndjson", Status("idle", 0, Array.Empty<RdpTaskEvent>()));
        WriteLine(dir, "status-running.ndjson", Status("running", 1, new[]
        {
            Event(1, RdpEventKinds.TaskStarted, "开始：TRRAS 日常", 1, 1),
        }));
        WriteLine(dir, "status-done.ndjson", Status("done", 1, new[]
        {
            Event(1, RdpEventKinds.TaskStarted, "开始：TRRAS 日常", 1, 1),
            Event(2, RdpEventKinds.TaskDone, "已完成：TRRAS 日常", 1, 1),
            Event(3, RdpEventKinds.Finished, "全部任务结束", 1, 1),
        }));
    }

    // ------------------------------------------------------------------ log

    private static void WriteLogs(string dir)
    {
        // 多行样本：先删再逐行追加。用 WriteLine 循环会把前面几行覆盖掉，只留最后一条。
        var path = Path.Combine(dir, "log-sample.ndjson");
        if (File.Exists(path)) File.Delete(path);

        var logs = new[]
        {
            new RdpLiveLog
            {
                CommandId = CommandId,
                Seq = 1,
                Time = FixedClock,
                TaskName = "TRRAS 日常",
                Message = "已连接到按键精灵服务器",
                Level = "info",
            },
            new RdpLiveLog
            {
                CommandId = CommandId,
                Seq = 2,
                Time = FixedClock,
                TaskName = "TRRAS 日常",
                Message = "正在执行：日常委托",
                Level = "info",
                Compact = true,
                Kind = "step",
            },
            new RdpLiveLog
            {
                CommandId = CommandId,
                Seq = 3,
                Time = FixedClock,
                TaskName = "TRRAS 日常",
                Message = "Unknown 级别必须保留，不能被降噪闸门滤掉",
                Level = "unknown",
                IsAbnormal = true,
            },
        };

        foreach (var log in logs)
        {
            var msg = Envelope("log", CommandId);
            msg["seq"] = log.Seq;
            msg["time"] = log.Time;
            msg["taskName"] = log.TaskName;
            msg["message"] = log.Message;
            msg["level"] = log.Level;
            msg["isAbnormal"] = log.IsAbnormal;
            msg["compact"] = log.Compact;
            msg["kind"] = log.Kind;
            AppendLine(dir, "log-sample.ndjson", msg);
        }
    }

    private static void WriteLogErrorCapture(string dir)
    {
        const string file = "log-error-capture.ndjson";
        var log = Envelope("log", CommandId);
        log["seq"] = 41;
        log["time"] = FixedClock;
        log["taskName"] = "daily";
        log["message"] = "reward could not be claimed";
        log["level"] = "info";
        log["isAbnormal"] = false;
        log["compact"] = false;
        log["kind"] = "";
        log["captureTail"] = 7;
        WriteLine(dir, file, log);

        var request = Envelope("capture_log_error", CommandId);
        request["taskName"] = "daily";
        request["captureId"] = "e43f1a2b3c4d";
        request["tailToken"] = 7;
        AppendLine(dir, file, request);

        log.Remove("captureTail");
        log["seq"] = 42;
        log["message"] = "[ERR] reward failed";
        log["level"] = "error";
        log["isAbnormal"] = true;
        log["rawCaptureId"] = "7_18c6ef7c5a80f000";
        AppendLine(dir, file, log);
    }

    // ---------------------------------------------------------------- stats

    private static void WriteStats(string dir)
    {
        // 值取自 FormatHelper.FormatSeconds 的真实输出（"03:00" / "02:55"），
        // LastTime 取统计落盘口径 "yyyy-MM-dd HH:mm:ss"（不是 ISO）。
        var records = new[]
        {
            new StatsRecord
            {
                Name = "TRRAS 日常",
                Count = 7,
                TotalSeconds = 1260,
                AverageSeconds = 180,
                AverageText = "03:00",
                LastSeconds = 175,
                LastText = "02:55",
                LastTime = "2026-11-30 22:00:00",
            },
        };

        var msg = Envelope("stats", CommandId);
        msg["records"] = records.ToList();
        WriteLine(dir, "stats-sample.ndjson", msg);
    }

    // ----------------------------------------------------------------- shot

    private static void WriteShot(string dir)
    {
        // 1x1 透明 PNG；大样本由 gen_large_shot.py 生成到临时目录，不入库（避免仓库塞 12 MB 文本）。
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==";
        var msg = Envelope("shot", CommandId);
        msg["taskName"] = "TRRAS 日常";
        msg["stage"] = "before_kill";
        msg["mime"] = "image/png";
        msg["width"] = 1;
        msg["height"] = 1;
        msg["data"] = png;
        WriteLine(dir, "shot-sample.ndjson", msg);
    }
}
