// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 卡片与浮层亚克力毛玻璃浓度（0..100%）轻量级持久化与实时联动总线（由「设置 → 外观与壁纸」统一调节）。
/// 独立存于 glass-ui.json，写盘走后台 400ms 去抖。
/// </summary>
internal static class GlassEffectSettings
{
    public const int DefaultLevel = 72;

    private static readonly object SyncGate = new();
    private static volatile int _level = -1;
    private static Timer? _saveTimer;
    private static bool _savePending;

    public static event Action<int>? LevelChanged;

    private static string SettingsPath => Path.Combine(AppPaths.BaseDir, "glass-ui.json");

    public static int Level
    {
        get
        {
            if (_level >= 0)
            {
                return _level;
            }

            lock (SyncGate)
            {
                if (_level < 0)
                {
                    _level = LoadFromDisk();
                }
                return _level;
            }
        }
    }

    public static string FormatBadge(int level) =>
        level <= 0 ? "纯实色" : $"{Math.Clamp(level, 0, 100)}%";

    public static void SetLevel(int level, bool persist = true)
    {
        var clamped = Math.Clamp(level, 0, 100);
        bool changed;
        lock (SyncGate)
        {
            changed = Level != clamped;
            _level = clamped;
            if (persist)
            {
                _savePending = true;
                ScheduleSave();
            }
        }
        if (changed) LevelChanged?.Invoke(clamped);
    }

    public static void FlushSave()
    {
        lock (SyncGate)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
            if (_savePending) _savePending = !WriteToDisk(_level);
        }
    }

    private static int LoadFromDisk()
    {
        var stage = "glass-settings.read";
        try
        {
            var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            stage = "glass-settings.parse";
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("level", out var prop) &&
                prop.TryGetInt32(out var val))
            {
                return Math.Clamp(val, 0, 100);
            }
            FailureLog.Write("glass-settings.invalid-level", level: FailureLog.Level.Warning);
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.glass-effect-settings.load-from-disk.29e5b88d", handledRoute: true);
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.glass-effect-settings.load-from-disk.a1e67a29", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, level: FailureLog.Level.Warning);
        }

        return DefaultLevel;
    }

    // 调用者已持有 SyncGate。过期回调只能检查自己的计时器，不能拿走新一轮保存。
    private static void ScheduleSave()
    {
        _saveTimer?.Dispose();
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            lock (SyncGate)
            {
                if (!ReferenceEquals(_saveTimer, timer)) return;
                FlushSave();
            }
        }, null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer = timer;
        timer.Change(400, Timeout.Infinite);
    }

    private static bool WriteToDisk(int level)
    {
        var correlation = Guid.NewGuid().ToString("N");
        var stage = "glass-settings.prepare-save";
        var path = SettingsPath;
        var temporary = $"{path}.{correlation}.tmp";
        var temporaryCreated = false;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = $"{{\"level\":{Math.Clamp(level, 0, 100)}}}";
            stage = "glass-settings.write-temporary";
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                stream.Write(Encoding.UTF8.GetBytes(payload));
            }
            stage = "glass-settings.replace";
            File.Move(temporary, path, overwrite: true);
            temporaryCreated = false;
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation);
            return false;
        }
        finally
        {
            if (temporaryCreated)
            {
                try { File.Delete(temporary); }
                catch (Exception error) { FailureLog.Write("glass-settings.remove-temporary", error, correlation); }
            }
        }
    }
}
