using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal static class McpOrchestrationConfiguration
{
    internal static string Revision(CalendarDocument document) =>
        McpConfiguration.Digest(EditableDocument(document));

    internal static object PublicCalendar(CalendarDocument document, bool calendarModeActive)
    {
        var library = document.Library ?? new List<TaskDefinition>();
        return new
        {
            section = "calendar",
            mode_active = calendarModeActive,
            calendar_mode = document.CalendarMode,
            migrated = document.Migrated,
            revision = Revision(document),
            document_revision = document.Revision,
            counts = new
            {
                library = library.Count(item => item is not null),
                archived = library.Count(item => item is { Archived: true }),
                daily_slots = (document.Daily ?? new List<CalendarSlot>()).Count(item => item is not null),
                week_rules = (document.Week ?? new Dictionary<int, List<CalendarSlot>>()).Count(pair => pair.Value is not null),
                day_rules = (document.Days ?? new Dictionary<string, List<CalendarSlot>>()).Count(pair => pair.Value is not null),
                bindings = (document.Bindings ?? new List<CalendarBinding>()).Count(item => item is not null),
                runs = (document.Runs ?? new List<CalendarRun>()).Count(item => item is not null),
            },
            daily = PublicSlots(document.Daily),
            week = PublicWeek(document.Week),
            days = PublicDays(document.Days),
            bindings = PublicBindings(document.Bindings),
            runs = PublicRuns(document.Runs),
        };
    }

    internal static object PublicLibraryRow(TaskDefinition definition)
    {
        var task = definition.Task ?? new TaskConfig();
        return new
        {
            id = definition.Id,
            archived = definition.Archived,
            version = definition.Version,
            legacy_id = definition.LegacyId,
            task = McpConfiguration.TaskRow.Capture(task),
        };
    }

    internal static object PublicLibraryDetail(TaskDefinition definition) => new
    {
        id = definition.Id,
        archived = definition.Archived,
        version = definition.Version,
        legacy_id = definition.LegacyId,
        details = McpConfiguration.PublicTaskDetail(definition.Task ?? new TaskConfig()),
    };

    internal static TaskConfig? PatchLibraryTask(TaskConfig? current, JsonElement patch, bool resetIdentity)
    {
        var draft = McpConfiguration.PatchTask(current, string.Empty, patch);
        if (draft is null) return null;

        draft.ChannelId = string.Empty;
        draft.ChannelDisplay = string.Empty;
        draft.Order = 1;
        draft.ScopeOrder = 0;
        draft.ConcurrentGroup = string.Empty;
        draft.ConcurrentPolicy = ConcurrentPolicies.WaitAll;
        draft.IsSelected = false;
        draft.IsCurrent = false;
        draft.StatusTone = "Idle";
        draft.BadgeText = "空闲";
        draft.TogglePending = false;
        draft.IsSubtaskExpanded = true;

        if (resetIdentity)
        {
            draft.McpTaskId = null;
            draft.DailyPlanId = null;
            foreach (var subtask in draft.Subtasks)
            {
                if (subtask is not null) subtask.Id = Guid.NewGuid().ToString("N");
            }
        }
        return draft;
    }

    internal static bool TryReadArchivePatch(JsonElement patch, out bool archived)
    {
        archived = false;
        if (!McpConfiguration.Fields(patch, "archived") ||
            !patch.TryGetProperty("archived", out var value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        archived = value.GetBoolean();
        return true;
    }

    internal static int FindDefinitionIndex(CalendarDocument document, string? id)
    {
        var key = (id ?? string.Empty).Trim();
        if (key.Length == 0 || document.Library is null) return -1;
        for (var index = 0; index < document.Library.Count; index++)
        {
            var item = document.Library[index];
            if (item is not null && string.Equals(item.Id?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return -1;
    }

    internal static int CountReferences(CalendarDocument document, string id)
    {
        var key = (id ?? string.Empty).Trim();
        if (key.Length == 0) return 0;
        var count = 0;
        foreach (var queue in EnumerateQueues(document))
        {
            foreach (var entry in queue.Entries ?? new List<CalendarEntry>())
            {
                if (entry is not null && string.Equals(entry.TaskId?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                    count++;
            }
        }
        foreach (var binding in document.Bindings ?? new List<CalendarBinding>())
        {
            if (binding is not null && string.Equals(binding.TaskId?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    internal static bool TryNormalizeRule(string? value, out string rule, out int weekday, out string? dayKey,
        out bool restorable)
    {
        weekday = -1;
        dayKey = null;
        restorable = false;
        var text = (value ?? string.Empty).Trim();
        if (string.Equals(text, "daily", StringComparison.OrdinalIgnoreCase))
        {
            rule = "daily";
            return true;
        }
        if (text.Length == 2 && (text[0] is 'w' or 'W') && text[1] is >= '0' and <= '6')
        {
            weekday = text[1] - '0';
            rule = "w" + weekday.ToString(CultureInfo.InvariantCulture);
            restorable = true;
            return true;
        }
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date) &&
            string.Equals(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), text, StringComparison.Ordinal))
        {
            rule = text;
            dayKey = text;
            weekday = ((int)date.DayOfWeek + 6) % 7;
            restorable = true;
            return true;
        }
        rule = string.Empty;
        return false;
    }

    internal static bool IsPastDay(string? dayKey, DateOnly today) =>
        dayKey is not null &&
        DateOnly.TryParseExact(dayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date) &&
        date < today;

    internal static List<CalendarSlot>? ParseRuleSlots(
        JsonElement value,
        IReadOnlySet<string> taskIds,
        IReadOnlySet<string> channelIds,
        out string error)
    {
        error = string.Empty;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 64)
        {
            error = "MCP_CONFIG_INVALID_SLOTS";
            return null;
        }

        var slots = new List<CalendarSlot>();
        var slotIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slotElement in value.EnumerateArray())
        {
            if (slotElement.ValueKind != JsonValueKind.Object ||
                !McpConfiguration.Fields(slotElement, "id", "time", "queues"))
            {
                error = "MCP_CONFIG_INVALID_SLOTS";
                return null;
            }

            var slotId = string.Empty;
            if (slotElement.TryGetProperty("id", out var idValue))
            {
                if (idValue.ValueKind != JsonValueKind.String)
                {
                    error = "MCP_CONFIG_INVALID_SLOTS";
                    return null;
                }
                slotId = (idValue.GetString() ?? string.Empty).Trim();
                if (slotId.Length > 64 || slotId.Any(char.IsControl))
                {
                    error = "MCP_CONFIG_INVALID_SLOTS";
                    return null;
                }
            }

            if (slotId.Length == 0) slotId = Guid.NewGuid().ToString("N");
            if (!slotIds.Add(slotId))
            {
                error = "MCP_CONFIG_INVALID_SLOTS";
                return null;
            }

            var time = NormalizeTime(slotElement);
            if (time == InvalidTime)
            {
                error = "MCP_CONFIG_INVALID_SLOTS";
                return null;
            }

            if (!TryParseQueues(slotElement, taskIds, channelIds, out var queues))
            {
                error = "MCP_CONFIG_INVALID_SLOTS";
                return null;
            }

            slots.Add(new CalendarSlot { Id = slotId, Time = time, Queues = queues });
        }

        return slots;
    }

    private const string InvalidTime = "__invalid__";

    private static string? NormalizeTime(JsonElement slot)
    {
        if (!slot.TryGetProperty("time", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String) return InvalidTime;
        var text = (value.GetString() ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? text
            : InvalidTime;
    }

    private static bool TryParseQueues(
        JsonElement slot,
        IReadOnlySet<string> taskIds,
        IReadOnlySet<string> channelIds,
        out List<CalendarQueue> queues)
    {
        queues = new List<CalendarQueue>();
        if (!slot.TryGetProperty("queues", out var value))
            return true;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 128)
            return false;

        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var queueElement in value.EnumerateArray())
        {
            if (queueElement.ValueKind != JsonValueKind.Object ||
                !McpConfiguration.Fields(queueElement, "channel_id", "enabled", "finish", "entries") ||
                !queueElement.TryGetProperty("channel_id", out var channelValue) ||
                channelValue.ValueKind != JsonValueKind.String)
                return false;

            var channelId = (channelValue.GetString() ?? string.Empty).Trim();
            if (channelId.Length > 128 || channelId.Any(char.IsControl) || !channelIds.Contains(channelId) ||
                !channels.Add(channelId))
                return false;

            var enabled = true;
            if (queueElement.TryGetProperty("enabled", out var enabledValue))
            {
                if (enabledValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                enabled = enabledValue.GetBoolean();
            }

            var finish = SessionFinishModes.Keep;
            if (queueElement.TryGetProperty("finish", out var finishValue))
            {
                if (finishValue.ValueKind != JsonValueKind.String) return false;
                var requested = (finishValue.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                if (requested is not (SessionFinishModes.Keep or SessionFinishModes.Disconnect or SessionFinishModes.Logoff))
                    return false;
                finish = requested;
            }

            if (!TryParseEntries(queueElement, taskIds, out var entries)) return false;
            queues.Add(new CalendarQueue
            {
                ChannelId = channelId,
                Enabled = enabled,
                Finish = finish,
                Entries = entries,
            });
        }
        return true;
    }

    private static bool TryParseEntries(
        JsonElement queue,
        IReadOnlySet<string> taskIds,
        out List<CalendarEntry> entries)
    {
        entries = new List<CalendarEntry>();
        if (!queue.TryGetProperty("entries", out var value))
            return true;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 512)
            return false;

        var tasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entryElement in value.EnumerateArray())
        {
            if (entryElement.ValueKind != JsonValueKind.Object ||
                !McpConfiguration.Fields(entryElement, "task_id", "enabled", "wait_seconds", "wait_timing"))
                return false;

            var taskId = string.Empty;
            if (entryElement.TryGetProperty("task_id", out var taskValue))
            {
                if (taskValue.ValueKind != JsonValueKind.String) return false;
                taskId = (taskValue.GetString() ?? string.Empty).Trim();
            }
            if (taskId.Length > 128 || taskId.Any(char.IsControl))
                return false;
            if (taskId.Length > 0 && (!taskIds.Contains(taskId) || !tasks.Add(taskId)))
                return false;

            var enabled = true;
            if (entryElement.TryGetProperty("enabled", out var enabledValue))
            {
                if (enabledValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                enabled = enabledValue.GetBoolean();
            }

            var waitSeconds = taskId.Length == 0 ? 30 : 0;
            if (entryElement.TryGetProperty("wait_seconds", out var waitValue))
            {
                if (waitValue.ValueKind != JsonValueKind.Number || !waitValue.TryGetInt32(out var seconds) ||
                    seconds is < 0 or > 3600)
                    return false;
                waitSeconds = seconds;
            }

            var timing = WaitTimings.AfterConnect;
            if (entryElement.TryGetProperty("wait_timing", out var timingValue))
            {
                if (timingValue.ValueKind != JsonValueKind.String) return false;
                var requested = (timingValue.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                if (requested is not (WaitTimings.BeforeConnect or WaitTimings.AfterConnect)) return false;
                timing = requested;
            }

            entries.Add(new CalendarEntry
            {
                TaskId = taskId,
                Enabled = enabled,
                WaitSeconds = waitSeconds,
                WaitTiming = timing,
            });
        }
        return true;
    }

    private static object EditableDocument(CalendarDocument document)
    {
        var library = document.Library ?? new List<TaskDefinition>();
        return new
        {
            schema_version = document.SchemaVersion,
            calendar_mode = document.CalendarMode,
            migrated = document.Migrated,
            library = library.Where(item => item is not null).Select(item => new
            {
                id = item.Id,
                archived = item.Archived,
                version = item.Version,
                legacy_id = item.LegacyId,
                details = McpConfiguration.PublicTaskDetail(item.Task ?? new TaskConfig()),
            }).ToArray(),
            daily = PublicSlots(document.Daily),
            week = PublicWeek(document.Week),
            days = PublicDays(document.Days),
            bindings = PublicBindings(document.Bindings),
        };
    }

    private static object[] PublicSlots(IEnumerable<CalendarSlot>? slots) =>
        (slots ?? Array.Empty<CalendarSlot>()).Where(slot => slot is not null).Select(slot => (object)new
        {
            id = slot.Id,
            time = slot.Time,
            queues = (slot.Queues ?? new List<CalendarQueue>()).Where(queue => queue is not null).Select(queue => new
            {
                channel_id = queue.ChannelId,
                enabled = queue.Enabled,
                finish = queue.Finish,
                entries = (queue.Entries ?? new List<CalendarEntry>()).Where(entry => entry is not null).Select(entry => new
                {
                    task_id = entry.TaskId,
                    enabled = entry.Enabled,
                    wait_seconds = entry.WaitSeconds,
                    wait_timing = entry.WaitTiming,
                }).ToArray(),
            }).ToArray(),
        }).ToArray();

    private static object[] PublicWeek(Dictionary<int, List<CalendarSlot>>? week) =>
        (week ?? new Dictionary<int, List<CalendarSlot>>()).OrderBy(pair => pair.Key).Select(pair => (object)new
        {
            weekday = pair.Key,
            slots = PublicSlots(pair.Value),
        }).ToArray();

    private static object[] PublicDays(Dictionary<string, List<CalendarSlot>>? days) =>
        (days ?? new Dictionary<string, List<CalendarSlot>>()).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (object)new
        {
            date = pair.Key,
            slots = PublicSlots(pair.Value),
        }).ToArray();

    private static object[] PublicBindings(IEnumerable<CalendarBinding>? bindings) =>
        (bindings ?? Array.Empty<CalendarBinding>()).Where(item => item is not null).Select(item => (object)new
        {
            task_id = item.TaskId,
            channel_id = item.ChannelId,
            target_key = item.TargetKey,
            script_path = item.ScriptPath,
            working_directory = item.WorkingDirectory,
            log_path = item.LogPath,
        }).ToArray();

    private static object[] PublicRuns(IEnumerable<CalendarRun>? runs) =>
        (runs ?? Array.Empty<CalendarRun>()).Where(run => run is not null).Select(run => (object)new
        {
            day = run.Day,
            slot_id = run.SlotId,
            channel_id = run.ChannelId,
            batch_id = run.BatchId,
            status = run.Status,
            time = run.Time,
            task_names = (run.TaskNames ?? new List<string>()).Where(name => name is not null).ToArray(),
            claimed_at = run.ClaimedAt,
        }).ToArray();

    private static IEnumerable<CalendarQueue> EnumerateQueues(CalendarDocument document)
    {
        foreach (var slot in document.Daily ?? new List<CalendarSlot>())
        {
            if (slot?.Queues is null) continue;
            foreach (var queue in slot.Queues)
            {
                if (queue is not null) yield return queue;
            }
        }
        foreach (var slots in (document.Week ?? new Dictionary<int, List<CalendarSlot>>()).Values)
        {
            foreach (var slot in slots ?? new List<CalendarSlot>())
            {
                if (slot?.Queues is null) continue;
                foreach (var queue in slot.Queues)
                {
                    if (queue is not null) yield return queue;
                }
            }
        }
        foreach (var slots in (document.Days ?? new Dictionary<string, List<CalendarSlot>>()).Values)
        {
            foreach (var slot in slots ?? new List<CalendarSlot>())
            {
                if (slot?.Queues is null) continue;
                foreach (var queue in slot.Queues)
                {
                    if (queue is not null) yield return queue;
                }
            }
        }
    }
}
