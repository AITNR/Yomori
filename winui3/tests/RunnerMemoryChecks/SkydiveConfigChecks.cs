using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class SkydiveConfigChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckLegacyKeys(ConfigManager manager, string path)
    {
        var locked = JsonSerializer.Deserialize<RdpChannel>("""{"input_locked":true}""")!;
        Check(locked.InputLocked && !locked.AllInputLocked, "Manual lock promoted to all-input lock");
        locked.AllInputLocked = true;
        locked.InputLocked = false;
        Check(JsonSerializer.Deserialize<RdpChannel>(JsonSerializer.Serialize(locked.Clone())) is { AllInputLocked: true, InputLocked: false }, "Independent lock lost");
        string legacy = """{"skydrive":{"default_engine":"old/low","default_model":"vision","profiles":[{"name":"one","channel_id":"a","instruction_template":"menu","engine_override":"x/high","model_override":"other"},{"name":"two","channel_id":"b"}]}}"""[1..^1];
        string current = """{"skydive":{"default_engine":"new/low"}}"""[1..^1];
        foreach (var (fields, useLegacy) in new[] {
            (legacy, true), (legacy + ",\"skydive\":null", true), ("\"skydive\":null," + legacy, true),
            (current, false), (current + "," + legacy, false), (legacy + "," + current, false) })
        {
            var json = "{" + fields + "}";
            File.WriteAllText(path, json);
            var loaded = manager.LoadExisting();
            var imported = JsonSerializer.Deserialize<AppConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            imported.Sanitize();
            manager.Save(loaded);
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            Check(saved.RootElement.TryGetProperty("skydive", out _) && !saved.RootElement.TryGetProperty("skydrive", out _),
                "Only the canonical section may be saved");
            foreach (var sky in new[] { loaded.Skydive, imported.Skydive, manager.LoadExisting().Skydive })
            {
                Check(!sky.ControlEnabled && !sky.ExternalEnabled && !sky.Copy().ExternalEnabled, "Legacy configuration enabled AI control");
                Check(sky.Profiles.All(p => p.Strategy == "auto" && p.Horizontal == 100 && p.Vertical == 100 && !p.Invert), "Legacy sensitivity");
                Check(sky.PreferredMode == SkydiveConfig.Subscription, "Legacy engine hints must not force native mode");
                Check(sky.DefaultEngine == (useLegacy ? "old/low" : "new/low"), "Section precedence depends on order");
                Check(sky.Profiles.Count == (useLegacy ? 2 : 0), "Profile sections were combined or lost");
                if (useLegacy) Check(sky.DefaultModel == "vision" && sky.Profiles[0].TemplateFor("a") == "menu" &&
                    sky.Profiles[0].EngineOverride == "x/high" && sky.Profiles[0].ModelOverride == "other" &&
                    sky.Profiles[1].ChannelId == "b", "Legacy profile changed");
            }
        }
        foreach (var (raw, expected) in new[] { ("native", SkydiveConfig.Native), ("subscription", SkydiveConfig.Subscription), ("unknown", "") })
        {
            var json = JsonSerializer.Serialize(new { skydive = new { preferred_mode = raw } });
            File.WriteAllText(path, json);
            var imported = JsonSerializer.Deserialize<AppConfig>(json)!;
            imported.Sanitize();
            Check(imported.Skydive.PreferredMode == expected && manager.LoadExisting().Skydive.PreferredMode == expected,
                "Invalid or explicit mode silently changed");
        }
        foreach (var invalid in new[] { "{\"skydrive\":true}", "{\"skydive\":[]}" })
        {
            File.WriteAllText(path, invalid);
            try { manager.LoadExisting(); throw new InvalidOperationException("Invalid section ignored"); }
            catch (JsonException) { Check(File.ReadAllText(path) == invalid, "Invalid input overwritten"); }
        }
    }

    internal static Task Run()
    {
        var root = Directory.CreateTempSubdirectory("yomori-sky-");
        try
        {
            string path = Path.Combine(root.FullName, "config.json");
            var manager = new ConfigManager(path);
            CheckLegacyKeys(manager, path);
            Check(!new AppConfig().Skydive.Enabled, "Fresh install exposed Skydive");
            foreach (string sectionKey in new[] { "skydive", "skydrive" })
            {
                File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> {
                    [sectionKey] = new { control_enabled = true, external_enabled = true, voice_enabled = true, microphone_id = "fixture" }
                }));
                var migrated = manager.LoadExisting();
                Check(migrated.Skydive.Copy() is { Enabled: false, ControlEnabled: true, ExternalEnabled: true,
                    VoiceEnabled: true, MicrophoneId: "fixture" }, "Old permissions must neither enable nor be lost");
                migrated.Skydive.Enabled = true;
                manager.Save(migrated);
                Check(manager.LoadExisting().Skydive.Copy().Enabled && !migrated.DeveloperMode, "Explicit opt-in did not round-trip independently");
                migrated.Skydive.Enabled = false;
                manager.Save(migrated);
                Check(manager.LoadExisting().Skydive is { Enabled: false, VoiceEnabled: true, ExternalEnabled: true }, "Disable cleared preferences");
            }
            Console.WriteLine("PASS Skydive developer gate: defaults, migration, copy and persistence");
            File.WriteAllText(path, "{\"update_channel\":\"beta\"}");
            var config = manager.LoadExisting();
            var sky = config.Skydive;
            Check(sky.DefaultModel == "" && sky.Profiles.Count == 0, "Legacy settings should start empty");
            Check(new SkydiveConfig().PreferredMode == SkydiveConfig.Subscription && sky.PreferredMode == SkydiveConfig.Subscription,
                "Fresh and missing sections must default to subscription");
            Check(sky.RealtimeModel == "sd-fast" && sky.ReasoningEffort == "low" && sky.DriveProfile == null, "Unexpected live defaults");
            Check(!sky.VoiceEnabled && !new SkydiveConfig().VoiceEnabled && sky.MicrophoneId.Length == 0, "Voice must default off");
            Check(!sky.Enabled && !sky.ControlEnabled && !sky.ExternalEnabled, "Missing section enabled control");
            sky.ControlEnabled = true;
            sky.ExternalEnabled = true;
            sky.VoiceEnabled = true;
            sky.MicrophoneId = "mic-test";
            sky.ReasoningEffort = "medium";
            sky.PreferredMode = SkydiveConfig.Native;
            var first = new SkydiveProfile { Name = "one", ChannelId = "a", ProcessExe = "game.exe", InstructionTemplate = "menu",
                Strategy = "relative", Horizontal = 135, Vertical = 80, Invert = true };
            var second = new SkydiveProfile { Name = "two", ChannelId = "a", ProcessExe = "game.exe", ModelOverride = "other" };
            var third = new SkydiveProfile { Name = "three", ChannelId = "b", InstructionTemplate = "describe" };
            sky.Profiles.AddRange(new[] { first, second, third });
            sky.DriveProfileId = first.Id;
            sky.DefaultModel = "vision";
            Check(sky.DefaultEngine == "" && second.EngineOverride == "", "Legacy model must not become an engine");
            sky.DefaultEngine = "assigned/medium";
            sky.Profiles[1] = second = second with { EngineOverride = "assigned/low" };
            manager.Save(config);
            var restored = manager.LoadExisting();
            Check(restored.Skydive.DriveProfile == first && restored.Skydive.RealtimeModel == "sd-fast" && restored.Skydive.ReasoningEffort == "medium", "Realtime profile was not preserved");
            Check(restored.Skydive.VoiceEnabled && restored.Skydive.MicrophoneId == "mic-test", "Explicit microphone preference lost");
            Check(restored.Skydive.Copy() is { ControlEnabled: true, ExternalEnabled: true }, "Explicit control preferences lost");
            var unplugged = restored.Skydive.Copy();
            unplugged.MicrophoneId = "line-interface-fixture";
            unplugged.Sanitize();
            Check(unplugged.MicrophoneId == "line-interface-fixture" && restored.Skydive.MicrophoneId == "mic-test",
                "A disconnected endpoint must retain its explicit preference without changing other profiles");
            var badDevice = restored.Skydive.Copy();
            badDevice.MicrophoneId = "bad\n";
            badDevice.Sanitize();
            Check(!badDevice.VoiceEnabled && badDevice.MicrophoneId == "" && restored.Skydive.VoiceEnabled, "Bad device inherited consent");
            var duplicate = restored.Skydive.Copy();
            duplicate.Profiles.Add(first);
            duplicate.Sanitize();
            Check(duplicate.DriveProfile == null && restored.Skydive.DriveProfile == first, "Ambiguous active profile was selected");
            Check(restored.UpdateChannel == "beta" && restored.Skydive.Profiles.SequenceEqual(new[] { first, second, third }), "Profile or channel changed after save");
            Check(first.TemplateFor("A") == "menu" && first.TemplateFor("b") == "" && first.TemplateFor(null) == "",
                "An old instruction must not follow a channel change");
            var edit = restored.Skydive.Copy();
            edit.RealtimeModel = "sd-test";
            edit.Profiles[1] = edit.Profiles[1] with { EngineOverride = "" };
            Check(edit.DefaultModel == "vision" && edit.Profiles[1].ModelOverride == "other" &&
                  restored.Skydive.Profiles[1].EngineOverride == "assigned/low" && restored.Skydive.RealtimeModel == "sd-fast",
                  "Changing realtime settings altered legacy preferences or the original profile");
            var copy = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(System.Text.Json.JsonSerializer.Serialize(restored))!;
            Check(copy.Skydive.PreferredMode == SkydiveConfig.Native, "Saved native mode lost during clone");
            copy.Skydive.PreferredMode = SkydiveConfig.Subscription;
            copy.Skydive.Profiles.RemoveAt(0);
            copy.Skydive.DefaultModel = "changed";
            copy.Skydive.Enabled = true;
            copy.Skydive.ControlEnabled = copy.Skydive.ExternalEnabled = false;
            Check(copy.Skydive.DefaultEngine == "assigned/medium" && copy.Skydive.Profiles[0].EngineOverride == "assigned/low", "Live preferences lost");
            Check(restored.Skydive.Profiles.Count == 3 && restored.Skydive.DefaultModel == "vision", "Clone shared mutable state");
            copy.Skydive.Profiles.Add(second with { ProcessExe = @"C:\game.exe", InstructionTemplate = new string('x', 1001) });
            copy.Sanitize();
            var repaired = copy.Skydive.Profiles.Last();
            Check(repaired.Id != second.Id && repaired.ProcessExe == "" && repaired.InstructionTemplate == "", "Unsafe or duplicate hints survived");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var section = doc.RootElement.GetProperty("skydive");
            Check(section.EnumerateObject().All(p => p.Name is "profiles" or "default_model" or "default_engine" or "preferred_mode" or "drive_profile_id" or "realtime_model" or "reasoning_effort" or "voice_enabled" or "microphone_id"
                or "enabled" or "control_enabled" or "external_enabled"), "Unexpected account state");
            foreach (var row in section.GetProperty("profiles").EnumerateArray())
                Check(row.EnumerateObject().All(p => p.Name is "id" or "name" or "channel_id" or "process_exe" or "model_override" or "engine_override" or "instruction_template"
                    or "input_strategy" or "horizontal_percent" or "vertical_percent" or "invert_vertical"), "Unexpected live window state");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { manager.Save(copy); throw new InvalidOperationException("Locked config replaced"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            var afterFailure = manager.LoadExisting().Skydive;
            Check(!afterFailure.Enabled && afterFailure.ControlEnabled && afterFailure.ExternalEnabled, "Failed save changed control preferences");
            Check(afterFailure.PreferredMode == SkydiveConfig.Native, "Failed save changed connection mode");
            Check(afterFailure.Profiles.SequenceEqual(sky.Profiles) && afterFailure.DefaultEngine == sky.DefaultEngine &&
                  afterFailure.DefaultModel == sky.DefaultModel, "Failed save changed previous file");
        }
        finally { root.Delete(recursive: true); }
        return Task.CompletedTask;
    }
}
