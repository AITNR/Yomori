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
/// 独立存于 glass-ui.json，不改动 config.json schema 与会话代理契约；写盘走后台 400ms 去抖，零 UI 阻塞。
/// </summary>
internal static class GlassEffectSettings
{
    public const int DefaultLevel = 72;

    private static readonly object SyncGate = new();
    private static int _level = -1;
    private static Timer? _saveTimer;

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
        var current = Level;
        if (current == clamped)
        {
            if (persist)
            {
                ScheduleSave(clamped);
            }
            return;
        }

        _level = clamped;
        LevelChanged?.Invoke(clamped);

        if (persist)
        {
            ScheduleSave(clamped);
        }
    }

    public static void FlushSave()
    {
        lock (SyncGate)
        {
            if (_saveTimer is not null)
            {
                _saveTimer.Dispose();
                _saveTimer = null;
                WriteToDisk(Math.Clamp(_level < 0 ? DefaultLevel : _level, 0, 100));
            }
        }
    }

    private static int LoadFromDisk()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path))
            {
                return DefaultLevel;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("level", out var prop) &&
                prop.TryGetInt32(out var val))
            {
                return Math.Clamp(val, 0, 100);
            }
        }
        catch
        {
            // 配置损坏或不可读时安全回退默认值
        }

        return DefaultLevel;
    }

    private static void ScheduleSave(int level)
    {
        lock (SyncGate)
        {
            if (_saveTimer is null)
            {
                _saveTimer = new Timer(_ =>
                {
                    int snapshot;
                    lock (SyncGate)
                    {
                        snapshot = _level < 0 ? DefaultLevel : _level;
                        _saveTimer?.Dispose();
                        _saveTimer = null;
                    }
                    WriteToDisk(snapshot);
                }, null, 400, Timeout.Infinite);
            }
            else
            {
                _saveTimer.Change(400, Timeout.Infinite);
            }
        }
    }

    private static void WriteToDisk(int level)
    {
        try
        {
            var path = SettingsPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = $"{{\"level\":{Math.Clamp(level, 0, 100)}}}";
            File.WriteAllText(path, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // 外观偏好落盘失败不影响主流程
        }
    }
}
