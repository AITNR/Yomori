using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 日历 V2 的备份校验与恢复入口。
/// 备份仍由迁移流程创建；恢复只接受带清单且文件名固定的 V2 快照，
/// 不会改写 config.json、旧日历或其他用户文件。
/// </summary>
public static class OrchestrationBackup
{
    public const string CalendarV2FileName = "daily_orchestration.v2.json";
    private const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// 用备份中的 V2 内容恢复日历文档，同时保留当前日历模式与当轮派发占用。
    /// 调用方成功恢复后应调用主控的日历时钟刷新接口。
    /// </summary>
    public static bool RestoreCalendarV2(string backupDirectory, string targetPath, long? expectedRevision = null)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory))
            throw new ArgumentException("备份目录不能为空。", nameof(backupDirectory));
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("目标文件不能为空。", nameof(targetPath));

        var target = Path.GetFullPath(targetPath);
        if (!string.Equals(Path.GetFileName(target), CalendarV2FileName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("只允许恢复 daily_orchestration.v2.json。", nameof(targetPath));

        var directory = Path.GetFullPath(backupDirectory);
        var manifestPath = Path.Combine(directory, ManifestFileName);
        if (expectedRevision.HasValue && new FileInfo(manifestPath).Length > 1024 * 1024)
            throw new InvalidDataException("备份清单过大。");
        if (!File.Exists(manifestPath))
            throw new InvalidDataException("备份目录缺少 manifest.json，未恢复。");

        BackupManifest manifest;
        try
        {
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            manifest = JsonSerializer.Deserialize<BackupManifest>(stream, ReadOptions)
                ?? throw new InvalidDataException("备份清单无效，未恢复。");
        }
        catch (JsonException error)
        {
            FailureLog.Write("calendar-restore.manifest", error);
            throw new InvalidDataException("备份清单无法解析，未恢复。", error);
        }

        var entry = manifest.Entries?.FirstOrDefault(item =>
            item is not null &&
            string.Equals(item.Kind, "calendar-v2", StringComparison.OrdinalIgnoreCase));
        if (entry is null || !entry.Exists)
            throw new InvalidDataException("备份中没有日历 V2 文件，未恢复。");
        if (!string.Equals(entry.FileName, CalendarV2FileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("备份清单中的日历文件名无效，未恢复。");

        var backupPath = Path.Combine(directory, CalendarV2FileName);
        if (!File.Exists(backupPath))
            throw new FileNotFoundException("备份中的日历 V2 文件不存在，未恢复。", backupPath);
        var length = new FileInfo(backupPath).Length;
        if (expectedRevision.HasValue && length > 32 * 1024 * 1024)
            throw new InvalidDataException("日历备份过大。");
        if (entry.Bytes != length)
            throw new InvalidDataException("备份中的日历 V2 文件大小与清单不符，未恢复。");

        CalendarDocument restored;
        try
        {
            using var stream = new FileStream(backupPath, FileMode.Open, FileAccess.Read,
                expectedRevision.HasValue ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
            if (expectedRevision.HasValue)
            {
                if (stream.Length != entry.Bytes || entry.Sha256 is not { Length: 64 } ||
                    !string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("日历备份摘要与清单不一致。");
                stream.Position = 0;
            }
            restored = JsonSerializer.Deserialize<CalendarDocument>(stream, ReadOptions)
                ?? throw new InvalidDataException("备份中的日历 V2 文件无效，未恢复。");
            restored.Normalize();
        }
        catch (JsonException error)
        {
            FailureLog.Write("calendar-restore.document", error);
            throw new InvalidDataException("备份中的日历 V2 无法解析，未恢复。", error);
        }

        if (string.Equals(Path.GetFullPath(backupPath), target, StringComparison.OrdinalIgnoreCase))
            return true;

        var store = new CalendarStore(target);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            CalendarDocument current;
            try
            {
                current = store.Read();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or InvalidDataException or JsonException)
            {
                FailureLog.Write("calendar-restore.read", error);
                throw new InvalidOperationException("当前日历计划无法读取，未覆盖原文件。请先处理当前文件后重试。", error);
            }

            if (expectedRevision.HasValue && current.Revision != expectedRevision) return false;
            var next = restored.Copy();
            if (expectedRevision.HasValue)
            {
                next.Migrated = current.Migrated;
                next.Runs.Clear();
            }
            // 恢复内容不能代替用户切换日历模式；当前已开启则保持开启，未开启则继续关闭。
            next.CalendarMode = current.CalendarMode;
            next.Revision = current.Revision;
            try
            {
                if (store.Save(next, current.Revision)) return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or InvalidDataException or JsonException)
            {
                FailureLog.Write("calendar-restore.save", error);
                throw new InvalidOperationException("保存恢复后的日历计划失败，当前文件未被覆盖。", error);
            }
        }

        throw new IOException("日历计划在恢复期间持续变化，未覆盖当前文件。");
    }

    private sealed class BackupManifest
    {
        public BackupManifest()
        {
        }

        public List<BackupEntry>? Entries { get; set; }
    }

    private sealed class BackupEntry
    {
        public BackupEntry()
        {
        }

        public string? Kind { get; set; }
        public string? FileName { get; set; }
        public bool Exists { get; set; }
        public long Bytes { get; set; }
        public string? Sha256 { get; set; }
    }
}
