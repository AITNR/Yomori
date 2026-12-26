using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class SkyDriveConfigChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static Task Run()
    {
        var root = Directory.CreateTempSubdirectory("yomori-sky-");
        try
        {
            string path = Path.Combine(root.FullName, "config.json");
            var manager = new ConfigManager(path);
            File.WriteAllText(path, "{\"update_channel\":\"beta\"}");
            var config = manager.LoadExisting();
            var sky = config.SkyDrive;
            Check(sky.DefaultModel == "" && sky.Profiles.Count == 0, "Legacy settings should start empty");
            var first = new SkyDriveProfile { Name = "one", ChannelId = "a", ProcessExe = "game.exe", InstructionTemplate = "menu" };
            var second = new SkyDriveProfile { Name = "two", ChannelId = "a", ProcessExe = "game.exe", ModelOverride = "other" };
            var third = new SkyDriveProfile { Name = "three", ChannelId = "b", InstructionTemplate = "describe" };
            sky.Profiles.AddRange(new[] { first, second, third });
            sky.DefaultModel = "vision";
            Check(sky.DefaultEngine == "" && second.EngineOverride == "", "Legacy model must not become an engine");
            sky.DefaultEngine = "assigned/medium";
            sky.Profiles[1] = second = second with { EngineOverride = "assigned/low" };
            manager.Save(config);
            var restored = manager.LoadExisting();
            Check(restored.UpdateChannel == "beta" && restored.SkyDrive.Profiles.SequenceEqual(new[] { first, second, third }), "Profile or channel changed after save");
            Check(first.TemplateFor("A") == "menu" && first.TemplateFor("b") == "" && first.TemplateFor(null) == "",
                "An old instruction must not follow a channel change");
            string[] models = ["other", "vision"];
            Check(restored.SkyDrive.ResolveModel(first.ModelOverride, models) == "vision" &&
                  restored.SkyDrive.ResolveModel(second.ModelOverride, models) == "other" &&
                  restored.SkyDrive.ResolveModel("missing", models) == null &&
                  restored.SkyDrive.ResolveModel("", new[] { "other" }) == null, "Unexpected model substitution");
            string[] engines = ["assigned/low", "assigned/medium"];
            Check(restored.SkyDrive.ResolveEngine("", engines) == "assigned/medium" &&
                  restored.SkyDrive.ResolveEngine(second.EngineOverride, engines) == "assigned/low" &&
                  restored.SkyDrive.ResolveEngine(second.ModelOverride, engines) == null &&
                  restored.SkyDrive.ResolveEngine("", ["assigned/low"]) == null &&
                  restored.SkyDrive.ResolveModel(second.EngineOverride, models) == null, "Unexpected engine substitution");
            var edit = restored.SkyDrive.Copy();
            edit.DefaultEngine = "";
            edit.Profiles[1] = edit.Profiles[1] with { EngineOverride = "" };
            Check(edit.ResolveEngine("", engines) == engines[0] && edit.DefaultModel == "vision" &&
                  edit.Profiles[1].ModelOverride == "other" && restored.SkyDrive.Profiles[1].EngineOverride == "assigned/low",
                  "Engine edit changed subscription preferences or original profile");
            var copy = restored.CloneWithTasks(Array.Empty<TaskConfig>());
            copy.SkyDrive.Profiles.RemoveAt(0);
            copy.SkyDrive.DefaultModel = "changed";
            Check(copy.SkyDrive.DefaultEngine == "assigned/medium" && copy.SkyDrive.Profiles[0].EngineOverride == "assigned/low", "Live preferences lost");
            Check(restored.SkyDrive.Profiles.Count == 3 && restored.SkyDrive.DefaultModel == "vision", "Clone shared mutable state");
            copy.SkyDrive.Profiles.Add(second with { ProcessExe = @"C:\game.exe", InstructionTemplate = new string('x', 1001) });
            copy.Sanitize();
            var repaired = copy.SkyDrive.Profiles.Last();
            Check(repaired.Id != second.Id && repaired.ProcessExe == "" && repaired.InstructionTemplate == "", "Unsafe or duplicate hints survived");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var section = doc.RootElement.GetProperty("skydrive");
            Check(section.EnumerateObject().All(p => p.Name is "profiles" or "default_model" or "default_engine"), "Unexpected account state");
            foreach (var row in section.GetProperty("profiles").EnumerateArray())
                Check(row.EnumerateObject().All(p => p.Name is "id" or "name" or "channel_id" or "process_exe" or "model_override" or "engine_override" or "instruction_template"), "Unexpected live window state");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { manager.Save(copy); throw new InvalidOperationException("Locked config replaced"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            var afterFailure = manager.LoadExisting().SkyDrive;
            Check(afterFailure.Profiles.SequenceEqual(sky.Profiles) && afterFailure.DefaultEngine == sky.DefaultEngine &&
                  afterFailure.DefaultModel == sky.DefaultModel, "Failed save changed previous file");
        }
        finally { root.Delete(recursive: true); }
        return Task.CompletedTask;
    }
}
