using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Services;

// Disposable Actions workspace only. Sample the production clock and configuration path,
// without opening a Host, granting authority, claiming a queue or running any program.
internal static class WindowPlacementChecks
{
    private static void Reject(Action edit)
    {
        try { edit(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Unexpected window save");
    }

    internal static async Task RunAsync(Action<bool> check)
    {
        var id = Guid.NewGuid();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        if (!Path.IsPathFullyQualified(root) || Directory.Exists(root)) throw new IOException();
        var workspace = new Workspace(id);
        try
        {
            if (workspace.Root != root) throw new IOException();
            await ExerciseAsync(workspace, check);
        }
        finally
        {
            workspace.Dispose();
            if (workspace.Root == root) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ExerciseAsync(Workspace workspace, Action<bool> check)
    {
        var path = Path.Combine(workspace.Root, "config.json");
        var placement = Path.Combine(workspace.Root, "window-placement.json");
        var manifest = Path.Combine(workspace.Root, "scheduled-plans.protected");
        var original = """
            { "window": {"x":-7,"y":20,"width":1200,"height":760,"maximized":false,
                         "unknown":{"x":12},"surface_layout_ratios":{"test":0.4},"surface_slot_order":["A"]},
              "local_execution_enabled":true, "future_setting": {"width":5} }
            """u8.ToArray();
        File.WriteAllBytes(path, original);
        var config = new WorkspaceConfiguration(workspace, null);
        var version = config.Version;
        var legacy = config.Window;
        check(legacy is { X: -7, Y: 20, Width: 1200, Height: 760, Maximized: false, PlacementVersion: null });
        void SaveJson(string json) => config.Edit(Guid.NewGuid(), "window-layout", json, null);
        void Save(WindowPreferences next) => SaveJson(JsonSerializer.Serialize(next));
        void Unchanged()
        {
            config.CheckCurrent();
            check(config.Version == version && File.ReadAllBytes(path).SequenceEqual(original));
        }

        // No grant (including a cancelled selection) must stay unconfigured across a save.
        Save(legacy with { X = 100 });
        Unchanged();
        check(!File.Exists(manifest));
        var first = config.Window;
        check(first is { X: 100, PlacementVersion.Length: 64 });
        Reject(() => Save(legacy with { X = 200 }));
        using (File.Open(path + ".write.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Reject(() => Save(first with { X = 200 }));
        check(config.Window.PlacementVersion == first.PlacementVersion);
        Save(first);
        check(config.Window.PlacementVersion == first.PlacementVersion);
        Unchanged();

        var store = new CalendarStore(Path.Combine(workspace.Root, "daily_orchestration.v2.json"));
        var doc = store.Read();
        doc.CalendarMode = true;
        doc.Library.Add(new() { Id = "fixture", Task = new() { Name = "fixture" } });
        doc.Daily = [new() { Id = "future", Time = "12:00", Queues = [new() { Entries = [new() { TaskId = "fixture" }] }] }];
        check(store.Save(doc, doc.Revision));
        var due = new List<string>();
        var clock = new LocalCalendar(workspace, false, null, config, _ => false, _ => null)
        {
            CheckPlanVersion = current => check(current.CalendarMode && current.Revision == doc.Revision && version == config.Version)
        };
        var noon = new DateTimeOffset(new DateTime(2030, 1, 15, 12, 0, 0, DateTimeKind.Local));
        Task Tick(int seconds) => clock.AdvanceAsync(noon.AddSeconds(seconds), (slot, _) => due.Add(slot),
            message => throw new InvalidOperationException(message));
        // The sentinel is deliberately not an authorization. Check that a save neither reads
        // nor replaces an existing protected file, even when it cannot be decoded.
        var sentinel = Guid.NewGuid().ToByteArray();
        File.WriteAllBytes(manifest, sentinel);
        await Tick(-1);
        Save(first with { X = -400, Y = 80, Width = 1400, Height = 900, Maximized = true });
        var reopened = new WorkspaceConfiguration(workspace, null);
        check(reopened.Window is { X: -400, Y: 80, Width: 1400, Height: 900, Maximized: true });
        check(reopened.Version == version && File.ReadAllBytes(manifest).SequenceEqual(sentinel));
        Unchanged();
        await Tick(0);
        await Tick(1);
        check(due is ["future"] && store.Read().Runs.Count == 0);

        var second = reopened.Window;
        Reject(() => Save(first with { Y = 12 }));
        Reject(() => Save(second with { X = 0, CloseAction = "exit" }));
        Reject(() => Save(second with { Y = 0, SurfaceSlotOrder = ["B"] }));
        Reject(() => Save(second with { Width = 900, SurfaceLayoutRatios = new() { ["test"] = 0.5 } }));
        Reject(() => Save(second with { Width = 65536 }));
        var json = JsonSerializer.Serialize(second with { Y = 0 });
        Reject(() => SaveJson(json.Insert(1, "\"Unknown\":true,")));
        Reject(() => SaveJson(json.Insert(1, "\"Y\":1,")));
        check(config.Window.PlacementVersion == second.PlacementVersion);
        check(File.ReadAllBytes(manifest).SequenceEqual(sentinel));

        // Revocation remains effective. Returning to the same coordinates must not permit
        // a stale command to overwrite the newer placement either.
        File.Delete(manifest);
        Save(second with { Maximized = false });
        Save(config.Window with { Maximized = true });
        Reject(() => Save(second with { Width = 880 }));
        check(!File.Exists(manifest));
        Unchanged();

        var valid = File.ReadAllBytes(placement);
        var modified = JsonNode.Parse(valid)!;
        modified["X"] = 222;
        var stale = config.Window;
        File.WriteAllBytes(placement, JsonSerializer.SerializeToUtf8Bytes(modified));
        Reject(() => Save(stale with { Width = 800 }));
        check(config.Window.X == 222 && config.Window.PlacementVersion != stale.PlacementVersion);
        Unchanged();
        foreach (var broken in new[] { "{"u8.ToArray(), new byte[513],
            JsonSerializer.SerializeToUtf8Bytes(new { Revision = Guid.NewGuid(), X = 101, Y = 0, Width = 1,
                Height = 2, Maximized = true, CloseAction = "exit" }) })
        {
            File.WriteAllBytes(placement, broken);
            var fallback = config.Window;
            check(fallback.X == legacy.X && fallback.Width == legacy.Width && fallback.CloseAction == legacy.CloseAction);
            Reject(() => Save(fallback with { X = 12 }));
            check(File.ReadAllBytes(placement).SequenceEqual(broken));
            Unchanged();
        }
        File.WriteAllBytes(placement, valid);
        // Even an external edit to a legacy coordinate still changes the full-file binding.
        foreach (var key in new[] { "x", "unknown", "future_setting", "local_execution_enabled" })
        {
            var raw = JsonNode.Parse(original)!;
            if (key is "x" or "unknown") raw["window"]![key] = 13;
            else if (key == "future_setting") raw[key]!["width"] = 9;
            else raw[key] = false;
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(raw));
            Reject(config.CheckCurrent);
            Reject(() => Save(config.Window with { Y = 10 }));
            check(new WorkspaceConfiguration(workspace, null).Version != version);
            File.WriteAllBytes(path, original);
        }
        Save(config.Window with { CloseAction = "exit" });
        var written = JsonNode.Parse(File.ReadAllBytes(path))!;
        check(config.Version != version && config.Window.CloseAction == "exit" && config.Window.X == -400);
        check(written["window"]!["x"]!.GetValue<int>() == -7 && written["window"]!["unknown"]!["x"]!.GetValue<int>() == 12);
        check(File.ReadAllBytes(placement).SequenceEqual(valid) && !File.Exists(manifest));
    }
}
