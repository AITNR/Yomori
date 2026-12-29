using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters;
using Yomori.Modules.ScriptAdapters.Contracts;
using Yomori.Services;

internal static class ScriptAdaptationChecks
{
    private static readonly Version TestVersion = new(2, 6, 0);

    internal static void ValidatePayload(string path, string? iconPath = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var payload = File.ReadAllText(path).Trim();
        var library = Read(Sign(key, payload), key, new Version(int.MaxValue, 0, 0)).Library;
        CheckBuiltInAdapterCatalog();
        CheckMetadataOnlyLogs(library);
        var source = FindAdaptationDirectory(path);
        ReplaySamples(library, Path.Combine(source, "samples"));
        Console.WriteLine($"PASS client adaptation decoder: {library.Projects.Count} projects, revision {library.Rev}");
        if (iconPath is not null) ValidateIcons(key, iconPath, library, Path.Combine(source, "icons"));
    }

    // Exercise both the embedded library and the package built from script-adaptations/projects.
    private static void CheckMetadataOnlyLogs(LaunchPresetLibrary library)
    {
        const string root = @"C:\scripts\sra";
        var profile = new LauncherProfile { ExeDirectory = root, ExistingRelativeDirs = { "log", "debug" } };
        var script = Path.Combine(root, "SRA.exe");
        var resolved = LaunchPresetResolver.Resolve(library, script, profile);
        Same("SRA project by entry", "sra", resolved.ProjectId);
        Same("SRA entry confidence", LaunchConfidence.FileName, resolved.Confidence);
        var plan = LaunchPresetResolver.ResolveLog(library, resolved, profile, script)
            ?? throw new InvalidOperationException("SRA log metadata missing");
        var task = new TaskConfig { ScriptPath = script };
        LaunchPresetResolver.ApplyLog(task, plan, library.Rev);
        Same("SRA log settings do not assign a launch preset", string.Empty, task.LaunchPresetId);
        Same("SRA log source", "sra", task.ExternalLogPresetId);
        Same("SRA directory", Path.Combine(root, "log"), task.ExternalLogPath);
        Same("SRA pattern", "SRA*.log", task.ExternalLogPattern);
        Same("SRA enabled, follow, recursive", (true, true, false),
            (task.ExternalLogEnabled, task.ExternalLogFollowTail, task.ExternalLogRecursive));
        Same("SRA keywords", true, task.ExternalLogKeywords.SequenceEqual(new[] { "ERROR", "失败" }));
        var adapter = ExternalLogAdapterRegistry.Select(new()
        {
            PresetId = task.LaunchPresetId, EntryName = Path.GetFileName(task.ScriptPath),
            LogPath = task.ExternalLogPath, LogPattern = task.ExternalLogPattern,
        });
        Same<IExternalLogAdapter?>("SRA local hints are metadata only", null, adapter);
        Same<IExternalLogAdapter?>("SRA remote hints omit the entry", null, ExternalLogAdapterRegistry.Select(new()
        {
            PresetId = task.LaunchPresetId, LogPath = task.ExternalLogPath, LogPattern = task.ExternalLogPattern,
        }));
        Same<IExternalLogAdapter?>("Explicit SRA ID has no dedicated adapter", null,
            ExternalLogAdapterRegistry.Select(new() { PresetId = "sra" }));
        const string raw = "[INFO] SRA task complete";
        var rows = new List<ExternalLogLine>();
        new ExternalLogPipeline(ExternalLogViews.Panel, null, adapter)
            .Append(ExternalLogFilter.Parse(raw, null), raw, null, rows);
        var row = rows.Single();
        Same("SRA default display and archive", (raw, raw, false), (row.Text, row.ArchiveText, row.Compact));

        task.ExternalLogTouched = true;
        task.ExternalLogPath = Path.Combine(root, "custom");
        task.ExternalLogPattern = "personal.log";
        LaunchPresetResolver.ApplyLog(task, plan, library.Rev + 1);
        Same("SRA edited settings survive re-resolution", (Path.Combine(root, "custom"), "personal.log", library.Rev),
            (task.ExternalLogPath, task.ExternalLogPattern, task.ExternalLogRev));

        var fallback = LaunchPresetResolver.ResolveLog(library, null, profile, "auto-mas.EXE")
            ?? throw new InvalidOperationException("Exact-entry log fallback missing");
        Same("Exact entry without project", ("entry:auto-mas.exe", Path.Combine(root, "debug"), "app.log"),
            (fallback.PresetId, fallback.Directory, fallback.Pattern));
        Same<LaunchLogPlan?>("Near entry has no entry-table match without a frontend", null,
            LaunchPresetResolver.ResolveLog(library, null, profile, "auto-mas-beta.exe"));

        // With a full resolution both executables have a generic frontend. Only an exact
        // entry match takes precedence over that frontend's default log pattern.
        CheckResolvedLog("auto-mas.EXE", "entry:auto-mas.exe", "app.log");
        CheckResolvedLog("auto-mas-beta.exe", "generic", "*.log");

        void CheckResolvedLog(string entry, string expectedId, string expectedPattern)
        {
            var path = Path.Combine(root, entry);
            var resolution = LaunchPresetResolver.Resolve(library, path, profile);
            Same($"{entry} is not a known project", string.Empty, resolution.ProjectId);
            Same($"{entry} default frontend", "generic", resolution.Frontend?.Id);
            var log = LaunchPresetResolver.ResolveLog(library, resolution, profile, path)
                ?? throw new InvalidOperationException($"Missing log resolution for {entry}");
            Same($"{entry} log source, directory and pattern", (expectedId, Path.Combine(root, "debug"), expectedPattern),
                (log.PresetId, log.Directory, log.Pattern));
        }
    }

    private static void ValidateIcons(ECDsa key, string path, LaunchPresetLibrary library, string iconDirectory)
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
            Same($"Icon matches source for {id}", true, png.SequenceEqual(File.ReadAllBytes(Path.Combine(iconDirectory, id + ".png"))));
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
        var source = Path.Combine(AppContext.BaseDirectory, "launch_presets.json");
        var document = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
        document["rev"] = LaunchPresetStore.Baseline.Rev + 1;
        CheckBuiltInAdapterCatalog();
        var maaEnd = document["projects"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "maaend")!.AsObject();
        maaEnd["logRules"] = JsonNode.Parse("""
            [{"file":"maafw.log","regex":"Tasker\\.Task\\.Starting.*\"entry\":\"(?<name>[A-Za-z]+)\"",
              "text":"▶ ${name}","kind":"TaskStart"}]
            """);
        var payload = document.ToJsonString();
        var package = Sign(key, payload);
        var snapshot = Read(package, key).Library;
        CheckMetadataOnlyLogs(LaunchPresetStore.Baseline);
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

    private static void CheckBuiltInAdapterCatalog()
    {
        var catalog = BuiltInCatalog.Default;
        Same("Built-in adapter descriptor count", 4, catalog.Descriptions.Count);
        Same("Built-in adapter descriptor order", true,
            catalog.Descriptions.Select(item => item.AdapterId).SequenceEqual(new[] { "m7a", "bgi", "maaend", "maabbb" }));

        Check(new("m7a:main", null, null, []), "m7a", typeof(March7thLogAdapter));
        Check(new("bgi:start", null, null, []), "bgi", typeof(BetterGILogAdapter));
        Check(new("maaend:direct", null, null, []), "maaend", typeof(MaaEndLogAdapter));
        Check(new("maabbb:direct", null, null, ["gui.log"]), "maabbb", typeof(MaaBbbLogAdapter));
        Check(new("maabbb:direct", null, null, ["maafw.log"]), "maaend", typeof(MaaEndLogAdapter));

        Same("MaaEnd has no content probe", null, catalog.Descriptions.Single(item => item.AdapterId == "maaend").Probe);
        Same("MAA_bbb has no content probe", null, catalog.Descriptions.Single(item => item.AdapterId == "maabbb").Probe);
        Same("March7th content probe is registered", true,
            catalog.Probe(["2026-11-05 21:32:05,502 | INFO | 当前界面", "+----------------------+"], out var probe));
        Same("March7th probe id", "m7a", probe.AdapterId);

        void Check(MatchInput input, string expectedId, Type expectedType)
        {
            Same($"Catalog match for {expectedId}", true, catalog.Select(input, out var selection));
            Same("catalog adapter ID", expectedId, selection.AdapterId);
            Same($"Catalog factory for {expectedId}", true,
                catalog.Create(selection, out var first) && first?.GetType() == expectedType);
            Same($"Catalog factory isolation for {expectedId}", true,
                catalog.Create(selection, out var second) && second?.GetType() == expectedType && !ReferenceEquals(first, second));
        }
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

    // CI writes the payload outside the checkout. A standalone runner may have sources beside the payload.
    private static string FindAdaptationDirectory(string payloadPath)
    {
        var starts = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory, new FileInfo(payloadPath).DirectoryName! };
        foreach (var start in starts)
        {
            for (DirectoryInfo? current = new(start); current is not null; current = current.Parent)
            {
                var candidate = Path.Combine(current.FullName, "script-adaptations");
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        throw new DirectoryNotFoundException($"找不到 script-adaptations/samples。已向上查找的起点为 {string.Join(", ", starts)}");
    }

    private static void ReplaySamples(LaunchPresetLibrary library, string directory)
    {
        var files = Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories);
        if (files.Length == 0)
            throw new InvalidDataException($"脚本适配样本目录中没有 JSON 文件：{directory}");

        var untested = library.Projects.Where(project => project.LogRules.Count > 0)
            .Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var file in files.OrderBy(path => path, StringComparer.Ordinal))
        {
            using var sample = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = sample.RootElement;
            var projectId = root.GetProperty("project").GetString();
            var project = library.Projects.SingleOrDefault(project => project.Id == projectId)
                ?? throw new InvalidDataException($"适配包缺少样本 {file} 对应的项目 {projectId}。");
            var rules = project.LogRules;
            // A sample can illustrate a proposed rule without changing the catalog used by users.
            if (root.TryGetProperty("exampleRule", out var example))
            {
                var rule = example.Deserialize<LogDisplayRule>() ?? throw new InvalidDataException(file);
                rule.Compile();
                rules = new List<LogDisplayRule> { rule };
            }
            else
            {
                untested.Remove(project.Id);
            }
            var lines = root.GetProperty("lines");
            if (lines.GetArrayLength() == 0) throw new InvalidDataException($"脚本适配样本没有回放行：{file}");
            var index = 0;
            foreach (var row in lines.EnumerateArray())
            {
                index++;
                var raw = row.GetProperty("raw").GetString()!;
                var name = row.GetProperty("file").GetString();
                var displayed = rules.Select(rule => rule.Match(raw, name, null)).FirstOrDefault(match => match is not null);
                Same($"{file} row {index}", row.GetProperty("expected").GetString(), displayed?.Text);
                Console.WriteLine($"- {projectId} · {name} → {displayed?.Text ?? "沿用原有显示"}");
            }
            count += index;
        }
        if (untested.Count > 0)
            throw new InvalidDataException($"以下项目的实际日志规则缺少回放样本：{string.Join(", ", untested)}");
        Console.WriteLine($"PASS adaptation replay: {files.Length} files, {count} rows");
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
