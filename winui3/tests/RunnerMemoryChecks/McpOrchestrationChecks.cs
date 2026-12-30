using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal static async Task CheckOrchestrationAsync()
    {
        var server = new YomoriMcpServer();
        try
        {
            await server.ExerciseOrchestrationAsync();
        }
        finally
        {
            server._listenerCts.Cancel();
            server._listenerCts.Dispose();
            if (Directory.Exists(server.PackageRoot)) Directory.Delete(server.PackageRoot, true);
        }
    }

    private async Task ExerciseOrchestrationAsync()
    {
        const string ciphertext = "DPAPI-CIPHERTEXT-FIXTURE";
        var calendarPath = Path.Combine(PackageRoot, "daily_orchestration.v2.json");
        _vm.CalendarPlans = new CalendarStore(calendarPath);
        _vm.CalendarModeActive = false;
        _vm.CalendarRefreshCalls = 0;
        _vm.ConfigStore = new ConfigManager(Path.Combine(PackageRoot, "config.json"));
        _vm.Config.Rdp.Channels = [new RdpChannel
        {
            Id = "alpha",
            Name = "Alpha",
            User = "fixture-user",
            Enabled = true,
        }];

        var legacy = new TaskConfig
        {
            McpTaskId = "legacy-one",
            TaskKind = TaskKinds.Script,
            Name = "shared-name",
            ChannelId = "alpha",
            Order = 1,
            Enabled = true,
            ScriptPath = @"X:\legacy.cmd",
        };
        _vm.HistoricalSource.Add(legacy);
        _vm.ConfigStore.Save(_vm.Config, "fixture");

        var initial = new CalendarDocument
        {
            Revision = 0,
            CalendarMode = false,
            Library =
            [
                new TaskDefinition
                {
                    Id = "library-one",
                    Version = 1,
                    Task = new TaskConfig
                    {
                        TaskKind = TaskKinds.Script,
                        Name = "shared-name",
                        Enabled = true,
                        ScriptPath = @"X:\calendar-one.cmd",
                        MasProfileJson = ciphertext,
                    },
                },
                new TaskDefinition
                {
                    Id = "library-two",
                    Version = 1,
                    Task = new TaskConfig
                    {
                        TaskKind = TaskKinds.Script,
                        Name = "calendar-two",
                        Enabled = true,
                        ScriptPath = @"X:\calendar-two.cmd",
                    },
                },
            ],
        };
        Check(_vm.CalendarPlans.Save(initial, 0), "seed calendar V2");
        Check(initial.Revision == 1, "seed revision");

        async Task<(bool IsError, JsonElement Data, string? Message)> Call(object args)
        {
            var raw = await ConfigToolAsync(JsonSerializer.SerializeToElement(args));
            var json = JsonSerializer.SerializeToElement(raw);
            if (json.TryGetProperty("structuredContent", out var data))
                return (false, data, null);
            var message = json.TryGetProperty("content", out var content) &&
                          content.ValueKind == JsonValueKind.Array &&
                          content.GetArrayLength() > 0 &&
                          content[0].TryGetProperty("text", out var text)
                ? text.GetString()
                : json.ToString();
            return (true, default, message);
        }

        static string Text(JsonElement data, string property) => data.GetProperty(property).GetString()!;
        static void NoCiphertext(JsonElement value)
        {
            var text = JsonSerializer.Serialize(value);
            Check(!text.Contains("DPAPI-CIPHERTEXT-FIXTURE", StringComparison.Ordinal),
                "MCP response must not expose encrypted profile ciphertext");
        }

        var readCalendar = await Call(new { action = "get", section = "calendar" });
        Check(!readCalendar.IsError, readCalendar.Message ?? "calendar read");
        Check(Text(readCalendar.Data, "section") == "calendar" &&
              !readCalendar.Data.GetProperty("calendar_mode").GetBoolean() &&
              !readCalendar.Data.GetProperty("mode_active").GetBoolean() &&
              Text(readCalendar.Data, "revision").Length == 64, "calendar summary");
        NoCiphertext(readCalendar.Data);

        var library = await Call(new { action = "get", section = "task_library" });
        Check(!library.IsError && library.Data.GetProperty("total").GetInt32() == 2, "task library read");
        NoCiphertext(library.Data);

        // Legacy MCP still targets the old queue even when a library task has the same display name.
        var legacyUpdate = await Call(new
        {
            action = "task_update",
            channel_id = "alpha",
            task_id = "legacy-one",
            patch = new { name = "legacy-renamed" },
        });
        // Saving the legacy queue materializes per-channel finish rows. Those are not script tasks.
        TaskConfig LegacyScript() => _vm.HistoricalSource.Single(t => !t.IsFinishTask && t.McpTaskId == "legacy-one");
        Check(legacyUpdate.IsError && LegacyScript().Name == legacy.Name, "legacy update rejected");
        var afterLegacy = _vm.CalendarPlans.Read();
        Check(afterLegacy.Library.Single(item => item.Id == "library-one").Task.Name == "shared-name",
            "legacy MCP must not rewrite the library by display name");

        _access = new LocalMcpAccess(null);
        var denied = await Call(new
        {
            action = "calendar_task_update", task_id = "library-one", patch = new { name = "should-not-save" },
        });
        Check(denied.IsError && denied.Message?.Contains("MCP_CALENDAR_WRITE_REQUIRES_TOKEN") == true &&
              _vm.CalendarPlans.Read().Revision == afterLegacy.Revision, "loopback-only caller cannot rewrite calendar");
        _access = new LocalMcpAccess("fixture-only");
        var editCalendar = await Call(new
        {
            action = "calendar_task_update",
            expected_revision = McpOrchestrationConfiguration.Revision(afterLegacy),
            task_id = "library-one",
            patch = new { name = "calendar-renamed", args = "--calendar" },
        });
        Check(!editCalendar.IsError && Text(editCalendar.Data, "status") == "updated", "calendar task update");
        NoCiphertext(editCalendar.Data);
        var afterEdit = _vm.CalendarPlans.Read();
        var edited = afterEdit.Library.Single(item => item.Id == "library-one");
        Check(edited.Task.Name == "calendar-renamed" && edited.Task.Args == "--calendar" &&
              edited.Task.MasProfileJson == ciphertext && edited.Task.ChannelId.Length == 0 &&
              edited.Task.ConcurrentGroup.Length == 0 && edited.Version == 2,
            "calendar task update preserves ciphertext and strips runtime queue fields");
        Check(ReferenceEquals(legacy, LegacyScript()) &&
              _vm.CalendarRefreshCalls > 0 && !afterEdit.CalendarMode,
            "calendar edit never rewrites the legacy queue or enables calendar mode");

        var stale = await Call(new
        {
            action = "calendar_task_update",
            expected_revision = new string('0', 64),
            task_id = "library-one",
            patch = new { name = "stale" },
        });
        Check(stale.IsError && stale.Message == "MCP_CONFIG_STALE", "stale calendar edit");

        var slots = new object[]
        {
            new
            {
                time = "08:00",
                queues = new object[]
                {
                    new
                    {
                        channel_id = "alpha",
                        finish = "keep",
                        entries = new object[]
                        {
                            new { task_id = "library-one", enabled = true },
                            new { enabled = true, wait_seconds = 5, wait_timing = "after_connect" },
                        },
                    },
                },
            },
        };
        var rule = await Call(new
        {
            action = "calendar_rule_replace",
            expected_revision = McpOrchestrationConfiguration.Revision(afterEdit),
            rule = "daily",
            slots,
        });
        Check(!rule.IsError && Text(rule.Data, "section") == "calendar", "calendar rule replace");
        NoCiphertext(rule.Data);
        var afterRule = _vm.CalendarPlans.Read();
        Check(afterRule.Daily.Count == 1 && afterRule.Daily[0].Queues[0].Entries.Count == 2 &&
              !afterRule.CalendarMode && !_vm.CalendarModeActive, "daily rule saved without enabling mode");

        var restDay = await Call(new
        {
            action = "calendar_rule_replace",
            expected_revision = McpOrchestrationConfiguration.Revision(afterRule),
            rule = "2099-01-01",
            slots = Array.Empty<object>(),
        });
        Check(!restDay.IsError, "explicit rest day");
        Check(_vm.CalendarPlans.Read().Days.TryGetValue("2099-01-01", out var daySlots) && daySlots.Count == 0,
            "empty day override is explicit rest");

        var restoreInheritance = await Call(new
        {
            action = "calendar_rule_restore",
            expected_revision = McpOrchestrationConfiguration.Revision(_vm.CalendarPlans.Read()),
            rule = "2099-01-01",
        });
        Check(!restoreInheritance.IsError && !_vm.CalendarPlans.Read().Days.ContainsKey("2099-01-01"),
            "restoring a day removes the explicit override");

        var past = await Call(new
        {
            action = "calendar_rule_replace",
            rule = "2000-01-01",
            slots = Array.Empty<object>(),
        });
        Check(past.IsError && past.Message == "MCP_CONFIG_PAST_DATE", "history is read-only");

        var invalidChannel = await Call(new
        {
            action = "calendar_rule_replace",
            rule = "w0",
            slots = new object[]
            {
                new { time = "09:00", queues = new object[] { new { channel_id = "missing" } } },
            },
        });
        Check(invalidChannel.IsError && invalidChannel.Message == "MCP_CONFIG_INVALID_SLOTS",
            "unknown channel rejected");

        var created = await Call(new
        {
            action = "calendar_task_create",
            patch = new { name = "calendar-created", script_path = @"X:\calendar-new.cmd" },
        });
        Check(!created.IsError && Text(created.Data, "status") == "created", "calendar task create");
        var createdId = Text(created.Data, "task_id");
        var createdDefinition = _vm.CalendarPlans.Read().Library.Single(item => item.Id == createdId);
        Check(createdDefinition.Version == 1 && createdDefinition.Task.ChannelId.Length == 0,
            "new library task starts at version 1 without runtime channel fields");

        var archived = await Call(new
        {
            action = "calendar_task_archive",
            expected_revision = McpOrchestrationConfiguration.Revision(_vm.CalendarPlans.Read()),
            task_id = createdId,
            patch = new { archived = true },
        });
        Check(!archived.IsError && archived.Data.GetProperty("item").GetProperty("archived").GetBoolean(),
            "calendar task archive");

        var removedTask = await Call(new
        {
            action = "calendar_task_remove",
            expected_revision = McpOrchestrationConfiguration.Revision(_vm.CalendarPlans.Read()),
            task_id = createdId,
        });
        Check(!removedTask.IsError && Text(removedTask.Data, "status") == "removed" &&
              _vm.CalendarPlans.Read().Library.All(item => item.Id != createdId),
            "unreferenced library task removal");

        var referenced = await Call(new
        {
            action = "calendar_task_remove",
            task_id = "library-one",
        });
        Check(referenced.IsError && referenced.Message == "MCP_CONFIG_TASK_IN_USE",
            "referenced library task cannot be deleted");
        Check(!_vm.CalendarPlans.Read().CalendarMode && !_vm.CalendarModeActive,
            "MCP never toggles calendar mode");
    }
}

public static class OrchestrationBackupChecks
{
    public static void Run()
    {
        const string ciphertext = "DPAPI-CIPHERTEXT-FIXTURE";
        using var fixture = new TempDirectory();
        var backupDirectory = Path.Combine(fixture.Path, "backup");
        var targetDirectory = Path.Combine(fixture.Path, "target");
        Directory.CreateDirectory(backupDirectory);
        Directory.CreateDirectory(targetDirectory);

        var backupDocument = new CalendarDocument
        {
            Revision = 7,
            CalendarMode = true,
            Library =
            [
                new TaskDefinition
                {
                    Id = "restored-task",
                    Version = 3,
                    Task = new TaskConfig
                    {
                        TaskKind = TaskKinds.Script,
                        Name = "restored",
                        ScriptPath = @"X:\restored.cmd",
                        MasProfileJson = ciphertext,
                    },
                },
            ],
            Daily =
            [
                new CalendarSlot
                {
                    Id = "slot-restored",
                    Time = "07:30",
                    Queues =
                    [
                        new CalendarQueue { ChannelId = "alpha", Finish = SessionFinishModes.Keep },
                    ],
                },
            ],
        };
        var backupPath = Path.Combine(backupDirectory, OrchestrationBackup.CalendarV2FileName);
        File.WriteAllText(backupPath, JsonSerializer.Serialize(backupDocument, new JsonSerializerOptions
        {
            WriteIndented = true,
        }));
        var length = new FileInfo(backupPath).Length;
        File.WriteAllText(Path.Combine(backupDirectory, "manifest.json"), JsonSerializer.Serialize(new
        {
            CreatedAt = DateTimeOffset.Now,
            Entries = new object[]
            {
                new
                {
                    Kind = "calendar-v2",
                    Source = backupPath,
                    FileName = OrchestrationBackup.CalendarV2FileName,
                    Exists = true,
                    Bytes = length,
                },
            },
        }));

        var targetPath = Path.Combine(targetDirectory, OrchestrationBackup.CalendarV2FileName);
        var store = new CalendarStore(targetPath);
        var current = new CalendarDocument
        {
            Revision = 0,
            CalendarMode = false,
        };
        Check(store.Save(current, 0), "seed restore target");
        Check(store.TryClaim(new CalendarRun
        {
            Day = "2026-12-20",
            SlotId = "*",
            ChannelId = "*",
            Token = "current-token",
            Status = "claimed",
        }, current.Revision), "seed current dispatch claim");

        Check(OrchestrationBackup.RestoreCalendarV2(backupDirectory, targetPath), "restore V2");
        var restored = store.Read();
        Check(restored.Library.Single().Id == "restored-task" &&
              restored.Library.Single().Task.MasProfileJson == ciphertext,
            "restore keeps DPAPI ciphertext and library content");
        Check(restored.Daily.Single().Id == "slot-restored" && restored.Revision == 2,
            "restore replaces editable content and increments revision");
        Check(!restored.CalendarMode, "restore must not enable calendar mode");
        Check(restored.Runs.Any(run => run.Token == "current-token"),
            "restore preserves current dispatch claims to prevent reruns");

        var rejectDifferentName = false;
        try
        {
            OrchestrationBackup.RestoreCalendarV2(backupDirectory, Path.Combine(targetDirectory, "other.json"));
        }
        catch (ArgumentException)
        {
            rejectDifferentName = true;
        }
        Check(rejectDifferentName, "restore only accepts the fixed V2 file name");

        const string invalidCurrent = "{ invalid calendar";
        File.WriteAllText(targetPath, invalidCurrent);
        var refusedInvalidCurrent = false;
        try
        {
            OrchestrationBackup.RestoreCalendarV2(backupDirectory, targetPath);
        }
        catch (InvalidOperationException)
        {
            refusedInvalidCurrent = true;
        }
        Check(refusedInvalidCurrent && File.ReadAllText(targetPath) == invalidCurrent,
            "restore refuses to overwrite an unreadable current V2 file");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TempDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("yomori-calendar-backup-").FullName;

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
