using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Services;

internal static class ScriptAdaptationChecks
{
    private static readonly Version TestVersion = new(2, 6, 0);

    internal static void ValidatePayload(string path, string? iconPath = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var payload = File.ReadAllText(path).Trim();
        var library = Read(Sign(key, payload), key, new Version(int.MaxValue, 0, 0)).Library;
        ReplaySamples(library);
        Console.WriteLine($"PASS client adaptation decoder: {library.Projects.Count} projects, revision {library.Rev}");
        if (iconPath is not null) ValidateIcons(key, iconPath, library);
    }

    private static void ValidateIcons(ECDsa key, string path, LaunchPresetLibrary library)
    {
        const string context = ScriptAdaptationIconPackage.SignatureContext;
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var payload = File.ReadAllText(path).Trim();
        var signed = Sign(key, payload, context);
        var package = ScriptAdaptationIconPackage.Read(signed, publicKey);
        Same("Icon revision", library.Rev, package.Revision);
        Reject(() => ScriptAdaptationIconPackage.Read(Sign(key, payload), publicKey));
        Reject(() => Read(signed, key));
        var unsignedChange = JsonNode.Parse(payload)!.AsObject();
        unsignedChange["rev"] = package.Revision == 1 ? 2 : 1;
        var tampered = Encoding.UTF8.GetString(signed).Replace(payload, unsignedChange.ToJsonString(), StringComparison.Ordinal);
        Reject(() => ScriptAdaptationIconPackage.Read(Encoding.UTF8.GetBytes(tampered), publicKey));

        foreach (var (id, png) in package.Icons)
        {
            Same("Icon belongs to project", true, library.Projects.Any(project => project.Id == id));
            Same("Icon matches source", true, png.SequenceEqual(File.ReadAllBytes(Path.Combine("script-adaptations", "icons", id + ".png"))));
        }
        if (package.Icons.Values.FirstOrDefault() is { } sample)
        {
            var wrongSize = sample.ToArray();
            wrongSize[19] = 1;
            RejectImage("fixture", wrongSize);
            RejectImage("fixture", sample[..^1]);
            RejectImage("fixture", new byte[ScriptAdaptationIconPackage.MaxIconBytes + 1]);
            RejectImage("../fixture", sample);
        }
        Console.WriteLine($"PASS client icon decoder: {package.Icons.Count} icons, revision {package.Revision}");

        void RejectImage(string id, byte[] png)
        {
            var invalid = JsonSerializer.Serialize(new
            {
                schema = 1,
                rev = package.Revision,
                icons = new Dictionary<string, byte[]> { [id] = png },
            });
            Reject(() => ScriptAdaptationIconPackage.Read(Sign(key, invalid, context), publicKey));
        }
    }

    internal static async Task Run()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var dispatchTask = new TaskConfig { Args = "manual", UseArgs = true };
        Same("Old task does not write binding", false, JsonSerializer.Serialize(dispatchTask).Contains("execution_binding"));
        dispatchTask.ExecutionBinding = "{\"summary\":\"demo\"}";
        var copy = JsonSerializer.Deserialize<TaskConfig>(JsonSerializer.Serialize(dispatchTask.Clone()))!;
        Same("Dispatch snapshot survives serialization", dispatchTask.ExecutionBinding, copy.ExecutionBinding);
        copy.ExecutionBinding = null;
        Same("Restore manual arguments", "manual", copy.Args);
        Same("Restore manual toggle", true, copy.UseArgs);
        Same("Independent dispatch undo", false, dispatchTask.ManualLaunch);
        var source = Path.Combine(AppContext.BaseDirectory, "launch_presets.json");
        var document = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
        document["rev"] = LaunchPresetStore.Baseline.Rev + 1;
        var maaEnd = document["projects"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "maaend")!.AsObject();
        maaEnd["logRules"] = JsonNode.Parse("""
            [{"file":"maafw.log","regex":"Tasker\\.Task\\.Starting.*\"entry\":\"(?<name>[A-Za-z]+)\"",
              "text":"▶ ${name}","kind":"TaskStart"}]
            """);
        var payload = document.ToJsonString();
        var package = Sign(key, payload);
        var snapshot = Read(package, key).Library;
        Same("Downloaded revision", LaunchPresetStore.Baseline.Rev + 1, snapshot.Rev);
        CheckMarch7thMain(key, document, snapshot);
        Reject(() => Read(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(package).Replace("TaskStart", "TaskDone")), key));

        document["schema"] = 2;
        Reject(() => Read(Sign(key, document.ToJsonString()), key));
        document["schema"] = 1;
        document["rev"] = LaunchPresetStore.Baseline.Rev - 1;
        Reject(() => Read(Sign(key, document.ToJsonString()), key));
        document["rev"] = snapshot.Rev;
        document["minAppVersion"] = "9.0.0";
        Reject(() => Read(Sign(key, document.ToJsonString()), key));
        document["minAppVersion"] = "0.0.0";
        maaEnd["entries"] = new JsonArray(JsonValue.Create("..\\MaaEnd.exe"));
        Reject(() => Read(Sign(key, document.ToJsonString()), key));
        maaEnd["entries"] = new JsonArray(JsonValue.Create("MaaEnd.exe"));
        maaEnd["commands"]!.AsArray()[0]!["args"] = "cmd.exe /c exit";
        Reject(() => Read(Sign(key, document.ToJsonString()), key));
        maaEnd["commands"]!.AsArray()[0]!["args"] = "";
        maaEnd["id"] = "m9a";
        Reject(() => Read(Sign(key, document.ToJsonString()), key));

        var baseline = LaunchPresetStore.Library;
        var task = new TaskConfig { ScriptProjectId = "maaend", ExternalLogPattern = "maafw.log", LaunchPresetId = "maaend:direct" };
        var previous = new ExternalLogPipeline(ExternalLogViews.Panel, null, new MaaEndLogAdapter(),
            displayRules: LaunchPresetStore.FindLogRules(baseline, task));
        LaunchPresetStore.Activate(snapshot);
        try
        {
            var rules = LaunchPresetStore.FindLogRules(LaunchPresetStore.Library, task);
            var updatedLocal = new ExternalLogPipeline(ExternalLogViews.Panel, null, new MaaEndLogAdapter(), displayRules: rules);
            var updatedRemote = new ExternalLogPipeline(ExternalLogViews.Panel, null, new MaaEndLogAdapter(),
                displayRules: rules, remoteLogPattern: "maafw.log");
            var rawView = new ExternalLogPipeline(ExternalLogViews.Raw, null, new MaaEndLogAdapter(), displayRules: rules);
            var original = Append(previous, "maafw.log");
            var local = Append(updatedLocal, "maafw.log");
            var remote = Append(updatedRemote, null);
            Same("Original archive", original.ArchiveText, local.ArchiveText);
            Same("Original kind for analysis", original.Kind, local.Kind);
            Same("Original text for analysis", original.Text, local.Text);
            Same("New text on local panel", "▶ VisitFriendsMain", local.PanelText);
            Same("Same text in remote panel", local.PanelText, remote.PanelText);
            Same("Raw mode ignores display rule", false, Append(rawView, "maafw.log").PanelCompact);
            Same("Wrong file keeps default projection", false,
                Append(new ExternalLogPipeline(ExternalLogViews.Panel, null, new MaaEndLogAdapter(), displayRules: rules), "other.log").DisplayOverride is not null);
            Same("Running round retains captured rules", false, original.DisplayOverride is not null);
        }
        finally
        {
            LaunchPresetStore.Activate(baseline);
        }

        if (OperatingSystem.IsWindows()) await CheckCacheEvidenceAsync(package, key, snapshot.Rev);
    }

    private static async Task CheckCacheEvidenceAsync(byte[] original, ECDsa key, int revision)
    {
        var fixture = Directory.CreateTempSubdirectory("yomori-adaptation-cache-");
        var path = Path.Combine(fixture.FullName, ScriptAdaptationPackage.AssetName);
        var lockPath = Path.Combine(fixture.FullName, "update.lock");
        const string id = "b8b500102276";
        const string sensitive = "synthetic-private-adaptation-input";
        const string asset = "script-adaptation.library";
        FailureLog.Configure(fixture.FullName, fixture.FullName);
        try
        {
            // Corrupt a signature while keeping the JSON envelope and validation input readable.
            var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(original).Replace("TaskStart", "TaskDone"));
            File.WriteAllBytes(path, tampered);
            File.WriteAllBytes(path + ".previous", original);
            var primary = ScriptAdaptationUpdates.ReadCache(path, bytes => Read(bytes, key), asset + "-primary", id);
            var backup = ScriptAdaptationUpdates.ReadCache(path + ".previous", bytes => Read(bytes, key), asset + "-backup", id);
            Same<ScriptAdaptationPackage?>("Tampered cache is rejected", null, primary);
            Same("Valid backup remains readable", revision, backup!.Library.Rev);

            await ScriptAdaptationUpdates.WriteCacheAsync(path, original, false, asset, id, CancellationToken.None);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    await ScriptAdaptationUpdates.WriteCacheAsync(path, tampered, true, asset, id, CancellationToken.None);
                    throw new InvalidOperationException("A locked cache was replaced.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                Same("Locked primary retains contents", true, File.ReadAllBytes(path).SequenceEqual(original));
            }
            await ScriptAdaptationUpdates.WriteCacheAsync(path, original, true, asset, id, CancellationToken.None);
            Same("Cache retry preserves the valid previous version", true, File.ReadAllBytes(path + ".previous").SequenceEqual(original));
            Same("No staging files left", false, Directory.EnumerateFiles(fixture.FullName, "*.tmp").Any());

            Task<FileStream> waiting;
            using (File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                waiting = ScriptAdaptationUpdates.LockCacheAsync(fixture.FullName, asset + "-lock-cache", id, CancellationToken.None);
            using (await waiting) { }

            string? notified = null;
            Action<string> subscribers = _ => throw new InvalidOperationException(sensitive);
            subscribers += correlation => notified = correlation;
            ScriptAdaptationUpdates.Notify(subscribers, asset + "-observer", id);
            Same("Second observer receives the same operation ID", id, notified);

            var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(fixture.FullName, "failures"), "*.log").SelectMany(File.ReadAllLines));
            foreach (var stage in new[] { "primary-validate-signature", "publish-cache", "lock-cache-busy", "lock-cache-recovered", "observer" })
                Same($"Correlated {stage}", true, journal.Split('\n').Any(line =>
                    line.Contains($"{asset}-{stage} ", StringComparison.Ordinal) && line.Contains($" {id} ", StringComparison.Ordinal)));
            Same("Private exception content omitted", false, journal.Contains(sensitive, StringComparison.Ordinal));
            Same("Cache path omitted", false, journal.Contains(fixture.FullName, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            FailureLog.Configure(null);
            fixture.Delete(recursive: true);
        }
    }

    private static void CheckMarch7thMain(ECDsa key, JsonObject document, LaunchPresetLibrary snapshot)
    {
        const string oldArgs = "main --non-interactive --after-finish None";
        const string exitArgs = "main --non-interactive --after-finish Exit";
        const string customArgs = "main --non-interactive --after-finish Shutdown";
        const string oldSummary = "按设置只跑已启用且已刷新的内容（日常 + 周常 + 体力）";

        var oldPayload = document.DeepClone();
        var oldProject = oldPayload["projects"]!.AsArray().Single(project => project!["id"]!.GetValue<string>() == "m7a")!;
        var oldMain = oldProject["commands"]!.AsArray().Single(command => command!["id"]!.GetValue<string>() == "main")!;
        oldMain["args"] = oldArgs;
        oldMain["summary"] = oldSummary;
        var cached = Read(Sign(key, oldPayload.ToJsonString()), key).Library;

        var baselineMain = Choices(LaunchPresetStore.Baseline).Single(choice => choice.Key == "m7a:main");
        var updatedMain = Choices(snapshot).Single(choice => choice.Key == "m7a:main");
        var cachedChoices = Choices(cached);
        var cachedMain = cachedChoices.Single(choice => choice.Key == "m7a:main");
        Same("Built-in March7th defaults to game exit", exitArgs, baselineMain.Args);
        Same("Updated March7th defaults to game exit", exitArgs, updatedMain.Args);
        Same("Old cached March7th defaults to game exit", exitArgs, cachedMain.Args);
        Same("Old cached March7th shows updated summary", baselineMain.Summary, cachedMain.Summary);
        Same("March7th routine keeps its own action", "routine --non-interactive --after-finish None",
            cachedChoices.Single(choice => choice.Key == "m7a:routine").Args);
        Same("March7th main remains the primary choice", "m7a:main", LaunchPresetResolver.Primary(cachedChoices)?.Key);
        Same("Cache contents still match the signed payload", oldArgs,
            cached.Projects.Single(project => project.Id == "m7a").Commands.Single(command => command.Id == "main").Args);

        var task = new TaskConfig { UseArgs = true, LaunchPresetId = "m7a:main", Args = oldArgs };
        Same<LaunchChoice?>("Saved None is not matched by the new preset", null, LaunchPresetResolver.Match(cachedChoices, task.Args));
        Same("Saved None is preserved before applying a choice", oldArgs, task.Args);
        LaunchPresetResolver.Apply(cachedMain, task, applyRecommended: false, logPlan: null, rev: cached.Rev);
        Same("Reapplying March7th main saves Exit", exitArgs, task.Args);

        oldMain["args"] = customArgs;
        var custom = Read(Sign(key, oldPayload.ToJsonString()), key).Library;
        Same("Explicit package action is preserved", customArgs, Choices(custom).Single(choice => choice.Key == "m7a:main").Args);

        static List<LaunchChoice> Choices(LaunchPresetLibrary library)
        {
            const string script = "March7th Assistant.exe";
            var profile = new LauncherProfile();
            return LaunchPresetResolver.BuildChoices(LaunchPresetResolver.Resolve(library, script, profile), profile, out _);
        }
    }

    private static void ReplaySamples(LaunchPresetLibrary library)
    {
        var directory = Path.Combine("script-adaptations", "samples");
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            using var sample = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = sample.RootElement;
            var projectId = root.GetProperty("project").GetString();
            var project = library.Projects.Single(project => project.Id == projectId);
            var rules = project.LogRules;
            // A sample can illustrate a proposed rule without changing the catalog used by users.
            if (root.TryGetProperty("exampleRule", out var example))
            {
                var rule = example.Deserialize<LogDisplayRule>() ?? throw new InvalidDataException(file);
                rule.Compile();
                rules = new List<LogDisplayRule> { rule };
            }
            foreach (var row in root.GetProperty("lines").EnumerateArray())
            {
                var raw = row.GetProperty("raw").GetString()!;
                var name = row.GetProperty("file").GetString();
                var displayed = rules.Select(rule => rule.Match(raw, name, null)).FirstOrDefault(match => match is not null);
                Same(file, row.GetProperty("expected").GetString(), displayed?.Text);
                Console.WriteLine($"- {projectId} · {name} → {displayed?.Text ?? "沿用原有显示"}");
            }
        }
    }

    private static ExternalLogLine Append(ExternalLogPipeline pipeline, string? fileName)
    {
        const string raw = "[2026-10-29 13:17:13.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
            "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Tasker.Task.Starting] " +
            "[details={\"entry\":\"VisitFriendsMain\"}]";
        var lines = new List<ExternalLogLine>();
        pipeline.Append(ExternalLogFilter.Parse(raw, null, false), raw, null, lines, fileName);
        return lines.Single();
    }

    private static ScriptAdaptationPackage Read(byte[] bytes, ECDsa key, Version? appVersion = null) =>
        ScriptAdaptationPackage.Read(bytes, key.ExportSubjectPublicKeyInfo(), appVersion ?? TestVersion, LaunchPresetStore.Baseline);

    private static byte[] Sign(ECDsa key, string payload, string context = ScriptAdaptationPackage.SignatureContext)
    {
        var id = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..16].ToLowerInvariant();
        var signature = key.SignData(Encoding.UTF8.GetBytes(context + payload),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Encoding.UTF8.GetBytes($$"""{"keyId":"{{id}}","signature":"{{Convert.ToBase64String(signature)}}","payload":{{payload}}}""");
    }

    private static void Reject(Action read)
    {
        try { read(); }
        catch (Exception error) when (error is InvalidDataException or CryptographicException) { return; }
        throw new InvalidOperationException("Accepted invalid adaptation package.");
    }

    private static void Same<T>(string label, T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
    }
}
