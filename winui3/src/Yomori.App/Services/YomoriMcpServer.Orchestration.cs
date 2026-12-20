using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private object PublicCalendar()
    {
        try
        {
            var document = _vm.CalendarPlans.Read();
            return Ok(McpOrchestrationConfiguration.PublicCalendar(document, _vm.CalendarModeActive));
        }
        catch (Exception error) when (IsCalendarStorageFailure(error))
        {
            FailureLog.Write("mcp.calendar-read", error);
            return Err("MCP_CALENDAR_UNAVAILABLE");
        }
    }

    private object PublicTaskLibrary(string? taskId, int? limit, string? cursor)
    {
        CalendarDocument document;
        try
        {
            document = _vm.CalendarPlans.Read();
        }
        catch (Exception error) when (IsCalendarStorageFailure(error))
        {
            FailureLog.Write("mcp.task-library-read", error);
            return Err("MCP_CALENDAR_UNAVAILABLE");
        }

        var revision = McpOrchestrationConfiguration.Revision(document);
        if (taskId is not null)
        {
            var index = McpOrchestrationConfiguration.FindDefinitionIndex(document, taskId);
            if (index < 0) return Err("MCP_CONFIG_INVALID_TASK");
            var definition = document.Library[index];
            return Ok(new
            {
                section = "task_library",
                revision,
                task_id = definition.Id,
                item = McpOrchestrationConfiguration.PublicLibraryDetail(definition),
            });
        }

        var rows = (document.Library ?? new List<TaskDefinition>())
            .Where(item => item is not null)
            .Select(McpOrchestrationConfiguration.PublicLibraryRow)
            .ToArray();
        return ConfigPage(rows, "config-task-library", limit, cursor, "task_library", null, revision);
    }

    private object EditCalendar(string action, string? revision, JsonElement args) => action switch
    {
        "calendar_task_create" or "calendar_task_update" or "calendar_task_archive" or "calendar_task_remove"
            => EditCalendarTask(action, revision, args),
        "calendar_rule_replace" or "calendar_rule_restore" => EditCalendarRule(action, revision, args),
        _ => Err("MCP_CONFIG_INVALID_ARGUMENTS"),
    };

    private object EditCalendarTask(string action, string? revision, JsonElement args)
    {
        var needsPatch = action is not "calendar_task_remove";
        if (needsPatch &&
            (!args.TryGetProperty("patch", out var patchValue) || patchValue.ValueKind != JsonValueKind.Object))
            return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        args.TryGetProperty("patch", out var patch);

        var readError = ReadCalendarForEdit(revision, out var current);
        if (readError is not null) return readError;

        var next = current.Copy();
        next.Library ??= new List<TaskDefinition>();
        var taskId = McpConfiguration.Text(args, "task_id");

        if (action == "calendar_task_create")
        {
            var task = McpOrchestrationConfiguration.PatchLibraryTask(null, patch, resetIdentity: true);
            if (task is null) return Err("MCP_CONFIG_INVALID_TASK_FIELDS");

            string id;
            do
            {
                id = Guid.NewGuid().ToString("N");
            } while (McpOrchestrationConfiguration.FindDefinitionIndex(next, id) >= 0);

            var definition = new TaskDefinition
            {
                Id = id,
                Task = task,
                Archived = false,
                LegacyId = null,
                Version = 1,
            };
            next.Library.Add(definition);
            var saveError = SaveCalendar(next, current.Revision, "mcp.calendar-task-create");
            if (saveError is not null) return saveError;
            return Ok(new
            {
                status = "created",
                section = "task_library",
                revision = McpOrchestrationConfiguration.Revision(next),
                task_id = definition.Id,
                item = McpOrchestrationConfiguration.PublicLibraryDetail(definition),
            });
        }

        var index = McpOrchestrationConfiguration.FindDefinitionIndex(next, taskId);
        if (index < 0) return Err("MCP_CONFIG_INVALID_TASK");
        var existing = next.Library[index];

        if (action == "calendar_task_update")
        {
            var task = McpOrchestrationConfiguration.PatchLibraryTask(existing.Task, patch, resetIdentity: false);
            if (task is null) return Err("MCP_CONFIG_INVALID_TASK_FIELDS");
            existing.Task = task;
            existing.Version = checked(existing.Version + 1);
            var saveError = SaveCalendar(next, current.Revision, "mcp.calendar-task-update");
            if (saveError is not null) return saveError;
            return Ok(new
            {
                status = "updated",
                section = "task_library",
                revision = McpOrchestrationConfiguration.Revision(next),
                task_id = existing.Id,
                item = McpOrchestrationConfiguration.PublicLibraryDetail(existing),
            });
        }

        if (action == "calendar_task_archive")
        {
            if (!McpOrchestrationConfiguration.TryReadArchivePatch(patch, out var archived))
                return Err("MCP_CONFIG_INVALID_TASK_FIELDS");
            if (existing.Archived == archived)
                return Ok(new
                {
                    status = "unchanged",
                    section = "task_library",
                    revision = McpOrchestrationConfiguration.Revision(next),
                    task_id = existing.Id,
                    item = McpOrchestrationConfiguration.PublicLibraryDetail(existing),
                });
            existing.Archived = archived;
            existing.Version = checked(existing.Version + 1);
            var saveError = SaveCalendar(next, current.Revision, "mcp.calendar-task-archive");
            if (saveError is not null) return saveError;
            return Ok(new
            {
                status = archived ? "archived" : "restored",
                section = "task_library",
                revision = McpOrchestrationConfiguration.Revision(next),
                task_id = existing.Id,
                item = McpOrchestrationConfiguration.PublicLibraryDetail(existing),
            });
        }

        if (action != "calendar_task_remove") return Err("MCP_CONFIG_INVALID_ARGUMENTS");
        if (McpOrchestrationConfiguration.CountReferences(next, existing.Id) > 0)
            return Err("MCP_CONFIG_TASK_IN_USE");

        var removedId = existing.Id;
        next.Library.RemoveAt(index);
        var removedError = SaveCalendar(next, current.Revision, "mcp.calendar-task-remove");
        if (removedError is not null) return removedError;
        return Ok(new
        {
            status = "removed",
            section = "task_library",
            revision = McpOrchestrationConfiguration.Revision(next),
            task_id = removedId,
        });
    }

    private object EditCalendarRule(string action, string? revision, JsonElement args)
    {
        if (!McpOrchestrationConfiguration.TryNormalizeRule(
                McpConfiguration.Text(args, "rule"), out var rule, out var weekday, out var dayKey, out var restorable))
            return Err("MCP_CONFIG_INVALID_RULE");

        var today = DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local);
        if (McpOrchestrationConfiguration.IsPastDay(dayKey, today))
            return Err("MCP_CONFIG_PAST_DATE");
        if (action == "calendar_rule_restore" && !restorable)
            return Err("MCP_CONFIG_INVALID_RULE");

        var readError = ReadCalendarForEdit(revision, out var current);
        if (readError is not null) return readError;
        var next = current.Copy();

        if (action == "calendar_rule_restore")
        {
            var removed = dayKey is not null
                ? next.Days.Remove(dayKey)
                : next.Week.Remove(weekday);
            if (!removed)
                return Ok(McpOrchestrationConfiguration.PublicCalendar(next, _vm.CalendarModeActive));
        }
        else
        {
            if (!args.TryGetProperty("slots", out var slotsValue))
                return Err("MCP_CONFIG_INVALID_ARGUMENTS");
            var taskIds = new HashSet<string>(
                (next.Library ?? new List<TaskDefinition>()).Where(item => item is not null)
                    .Select(item => (item.Id ?? string.Empty).Trim())
                    .Where(id => id.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            var channelIds = new HashSet<string>(
                _vm.Config.Rdp.Channels.Where(channel => channel is not null)
                    .Select(channel => (channel.Id ?? string.Empty).Trim()),
                StringComparer.OrdinalIgnoreCase)
            {
                string.Empty,
            };
            var slots = McpOrchestrationConfiguration.ParseRuleSlots(slotsValue, taskIds, channelIds, out var slotError);
            if (slots is null) return Err(slotError);

            if (dayKey is not null) next.Days[dayKey] = slots;
            else if (!restorable) next.Daily = slots;
            else next.Week[weekday] = slots;
        }

        var saveError = SaveCalendar(next, current.Revision, "mcp.calendar-rule");
        if (saveError is not null) return saveError;
        return Ok(McpOrchestrationConfiguration.PublicCalendar(next, _vm.CalendarModeActive));
    }

    private object? ReadCalendarForEdit(string? revision, out CalendarDocument document)
    {
        document = null!;
        try
        {
            var current = _vm.CalendarPlans.Read();
            if (revision is not null && revision != McpOrchestrationConfiguration.Revision(current))
                return Err("MCP_CONFIG_STALE");
            document = current;
            return null;
        }
        catch (Exception error) when (IsCalendarStorageFailure(error))
        {
            FailureLog.Write("mcp.calendar-read", error);
            return Err("MCP_CALENDAR_UNAVAILABLE");
        }
    }

    private object? SaveCalendar(CalendarDocument next, long expectedRevision, string operation)
    {
        try
        {
            if (!_vm.CalendarPlans.Save(next, expectedRevision)) return Err("MCP_CONFIG_STALE");
            _vm.RefreshCalendarClock();
            return null;
        }
        catch (Exception error) when (IsCalendarStorageFailure(error))
        {
            FailureLog.Write(operation, error);
            return Err("MCP_CONFIG_SAVE_FAILED");
        }
    }

    private static bool IsCalendarStorageFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or OverflowException;
}
