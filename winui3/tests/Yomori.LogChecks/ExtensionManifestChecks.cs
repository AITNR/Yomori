using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Yomori.Modules.Extensions;
using Yomori.Modules.ScriptAdapters;
using static Yomori.Modules.Extensions.ExtensionContract;

internal static class ExtensionManifestChecks
{
    private const string Id = "demo.aliases";
    private const string Resource = "data/info.json";
    private const string Manifest = """
        {
          "kind":"data-pack", "id":"demo.aliases", "packageVersion":"1.0.0",
          "contractMajor":1, "minimumHostVersion":"2.0.0",
          "requiredCapabilities":["script.aliases"], "resources":["data/info.json"]
        }
        """;
    private const string Data = """{"aliases":["示例"]}""";
    private static readonly Version Host = new(2, 0, 0);

    private static ExtensionManifest[] BuiltIns() => BuiltInCatalog.Default.Descriptions.Select(descriptor =>
        new ExtensionManifest(ExtensionKind.BuiltIn, descriptor.AdapterId, Host, Major, Host,
            ["log.adapter"], [], [])).ToArray();

    private static string AddField(string property) => Manifest.Insert(1, property + ",");
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static string WithResources(string manifest, IEnumerable<string> names) =>
        manifest.Replace("[\"data/info.json\"]", JsonSerializer.Serialize(names));

    public static void CheckContract()
    {
        var registered = BuiltIns();
        var validator = new ExtensionManifestValidator(Host, registered);
        CheckScopedTrace();
        ExtensionManifest Parse(string json) => validator.ReadDataPack(Bytes(json));
        var pack = Parse(Manifest);
        Expect(pack.Id == Id && pack.Kind == ExtensionKind.DataPack && pack.PackageVersion == new Version(1, 0, 0)
            && pack.OptionalCapabilities.IsEmpty && pack.Resources.Single() == Resource, "Data pack defaults changed.");
        var capturedIds = new List<string>();
        validator.ReadDataPack(Bytes(Manifest), capturedIds.Add);
        Expect(capturedIds.Count == 1 && capturedIds[0] == Id,
            "A unique valid extension ID must be captured exactly once.");
        void ExpectNoCapturedId(string json, string sample)
        {
            var captured = new List<string>();
            Invalid(() => validator.ReadDataPack(Bytes(json), captured.Add), sample);
            Expect(captured.Count == 0, "An ambiguous or invalid extension ID must not be captured: " + sample);
        }
        ExpectNoCapturedId(AddField("\"id\":\"" + Id + "\""), "duplicate ID");
        ExpectNoCapturedId(Manifest.Replace(Id, "Demo"), "invalid ID");
        ExpectNoCapturedId(Manifest.Replace("\"id\":\"" + Id + "\"", "\"id\":1"), "non-string ID");
        var optional = Parse(AddField("\"optionalCapabilities\":[\"future.display\",\"script.fields\"]"));
        Expect(optional.OptionalCapabilities.Single() == "script.fields", "Only supported optional capabilities may survive.");
        var metadata = ExtensionManifestValidator.ReadResource(optional, Bytes("""{"fields":{"status":"状态"}}"""));
        Expect(metadata.Fields["status"] == "状态", "The host must retain declared field labels.");

        foreach (var builtIn in registered)
            Invalid(() => Parse(Manifest.Replace(Id, builtIn.Id)), "Built-in ID collision: " + builtIn.Id);
        Invalid(() => new ExtensionManifestValidator(Host, [registered[0], registered[0]]), "Duplicate built-in");
        Invalid(() => new ExtensionManifestValidator(Host, [pack]), "Data pack in built-in catalog");
        Invalid(() => new ExtensionManifestValidator(Host, [registered[0] with { ContractMajor = 2 }]), "Built-in contract");

        var maxPaths = Enumerable.Range(0, MaxResources).Select(i => i + ".json").ToArray();
        var optionalNames = Enumerable.Range(0, MaxCapabilities - 1).Select(i => "f" + i).ToArray();
        Parse(WithResources(Manifest, maxPaths));
        Parse(AddField("\"optionalCapabilities\":" + JsonSerializer.Serialize(optionalNames)));
        foreach (var invalid in new[]
        {
            "{}", "[]", "{", Manifest.Replace("data-pack", "built-in"), Manifest.Replace(Id, "Demo"),
            Manifest.Replace(Id, "a..b"), Manifest.Replace(Id, new string('z', 65)),
            Manifest.Replace("1.0.0", "1.0"), Manifest.Replace("1.0.0", "01.0.0"), Manifest.Replace("2.0.0", "2.0.1"),
            Manifest.Replace("\"contractMajor\":1", "\"contractMajor\":2"), Manifest.Replace(":1,", ":\"1\","),
            Manifest.Replace("script.aliases", "log.adapter"), Manifest.Replace("script.aliases", "future.required"),
            AddField("\"id\":\"second\""), AddField("\"commandLine\":\"blocked\""), AddField("\"entry\":\"blocked.dll\""),
            AddField("\"optionalCapabilities\":[\"script.aliases\"]"), AddField("\"optionalCapabilities\":null"),
            AddField("\"optionalCapabilities\":" + JsonSerializer.Serialize(optionalNames.Append("extra"))),
            WithResources(Manifest, []), Manifest.Replace("[\"data/info.json\"]", "[1]"),
            WithResources(Manifest, maxPaths.Append("extra.json")),
        }) Invalid(() => Parse(invalid), invalid);

        foreach (var (invalid, reason) in new (string Manifest, string Reason)[]
        {
            (Manifest.Replace("1.0.0", "1.0"), "版本必须包含主、次和修订三个数字。"),
            (Manifest.Replace("1.0.0", "01.0.0"), "扩展清单的 packageVersion 版本格式无效。"),
            (Manifest.Replace("data-pack", "built-in"), "磁盘清单只允许数据包。"),
            (Manifest.Replace("\"contractMajor\":1", "\"contractMajor\":\"1\""), "契约主版本必须是整数。"),
            (Manifest.Replace("[\"script.aliases\"]", "[1]"), "扩展清单的 requiredCapabilities 只能包含文本。"),
            (Manifest.Replace("2.0.0", "2.0.x"), "扩展清单的 minimumHostVersion 版本格式无效。"),
            (AddField("\"commandLine\":\"blocked\""), "扩展清单含有未允许的字段。"),
        })
        {
            var candidate = validator.ReadDataPackCandidate(Bytes(invalid));
            Expect(candidate.Manifest is null && candidate.StableId == Id && candidate.Failure == reason,
                "An early manifest failure must retain the stable ID and exact reason: " + reason);
        }
        var invalidId = validator.ReadDataPackCandidate(Bytes(Manifest.Replace(Id, "Demo")));
        Expect(invalidId.Manifest is null && invalidId.StableId is null &&
            invalidId.Failure == "扩展 ID 必须是稳定的小写标识符。",
            "An invalid ID must not be guessed as a stable ID.");
        var duplicateId = validator.ReadDataPackCandidate(Bytes(AddField("\"id\":\"" + Id + "\"")));
        Expect(duplicateId.Manifest is null && duplicateId.StableId is null &&
            duplicateId.Failure == "扩展清单含有重复字段。",
            "Duplicate IDs must not be guessed as a stable ID.");

        Parse(Manifest.PadRight(MaxManifestBytes));
        Invalid(() => Parse(Manifest.PadRight(MaxManifestBytes + 1)), "Manifest size");
        foreach (var invalid in new[]
        {
            "{}", "[]", "{", """{"fields":{"status":"未声明"}}""", """{"commandLine":"blocked"}""",
            """{"aliases":[1]}""", """{"aliases":["x"],"aliases":["y"]}""", """{"aliases":[{"script":"blocked"}]}""",
            JsonSerializer.Serialize(new { aliases = Enumerable.Repeat("label", MaxEntriesPerResource + 1) }),
        }) Invalid(() => ExtensionManifestValidator.ReadResource(pack, Bytes(invalid)), invalid);
    }

    private static void CheckScopedTrace()
    {
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var first = new List<ExtensionTraceStage>();
        var second = new List<ExtensionTraceStage>();
        var firstTrace = new ExtensionTraceSink(first.Add);
        var secondTrace = new ExtensionTraceSink(second.Add);
        var malformed = Bytes("{");
        var without = validator.ReadDataPackCandidate(malformed);
        var withFirst = validator.ReadDataPackCandidate(malformed, firstTrace);
        Expect(without == withFirst && without.Manifest is null && without.Failure is not null,
            "Tracing must preserve the actual rejection.");
        Expect(first.SequenceEqual(new[] { ExtensionTraceStage.ReadJson, ExtensionTraceStage.ReadManifestCandidate })
            && second.Count == 0, "The first trace must receive distinct typed stages in order.");
        validator.ReadDataPackCandidate(malformed);
        Expect(first.Count == 2, "Default null trace must not inherit the last reader's sink.");
        var withSecond = validator.ReadDataPackCandidate(malformed, secondTrace);
        Expect(without == withSecond && first.Count == 2 && second.SequenceEqual(first),
            "Two sinks must be isolated.");
        var failingCalls = 0;
        var failing = new ExtensionTraceSink(_ =>
        {
            failingCalls++;
            throw new InvalidOperationException("synthetic observer failure");
        });
        Expect(validator.ReadDataPackCandidate(malformed, failing) == without && failingCalls == 2,
            "A diagnostic callback failure must not replace the original rejection.");
        validator.ReadDataPack(Bytes(Manifest), trace: firstTrace);
        Expect(first.Count == 2, "A successful read must not emit a handled exception route.");

        using var temp = new TempDirectory();
        var stages = new List<ExtensionTraceStage>();
        var reader = new ExtensionPackageReader(Path.Combine(temp.Path, "missing"), validator,
            new ExtensionTraceSink(stages.Add));
        var missing = reader.Discover();
        Expect(missing.Failure is not null &&
            stages.SequenceEqual(new[] { ExtensionTraceStage.OpenRoot, ExtensionTraceStage.Discover }),
            "Discover must propagate the same scoped trace from an unavailable root.");
        stages.Clear();
        var check = reader.Check(Id, new[] { "candidate" }, previous: null);
        Expect(check.Failure is not null && check.Enabled is null &&
            stages.SequenceEqual(new[] { ExtensionTraceStage.OpenRoot, ExtensionTraceStage.Check }),
            "The explicit Check caller retains the scoped trace and original rejection.");
    }

    public static void CheckPaths()
    {
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        foreach (var path in new[]
        {
            "../a.json", "data/../a.json", @"..\a.json", @"C:\a.json", "C:/a.json", "C:a.json", @"\\server\a.json",
            "/a.json", "//server/a.json", "data//a.json", "data/./a.json", "data./a.json", "a.json:stream.json",
            "a.json ", "NUL.json", "COM1/ok.json", "manifest.json", "payload.dll", "run.cmd", "run.ps1", "a\0.json",
        })
        {
            var invalid = WithResources(Manifest, [path]);
            Invalid(() => validator.ReadDataPack(Bytes(invalid)), path);
        }
        Invalid(() => validator.ReadDataPack(Bytes(WithResources(Manifest, [Resource, "DATA/INFO.JSON"]))), "Case alias");
        ExtensionPackageReader.CheckAttributes(FileAttributes.Directory, directory: true);
        ExtensionPackageReader.CheckAttributes(FileAttributes.Normal, directory: false);
        Invalid(() => ExtensionPackageReader.CheckAttributes(FileAttributes.Directory | FileAttributes.ReparsePoint, true), "Junction");
        Invalid(() => ExtensionPackageReader.CheckAttributes(FileAttributes.ReparsePoint, false), "File link");
        Invalid(() => ExtensionPackageReader.CheckAttributes(FileAttributes.Directory, false), "Directory as file");
        CheckReparsePoints();
    }

    private static void CheckReparsePoints()
    {
        Expect(OperatingSystem.IsWindows(), "Extension reparse-point check requires Windows symbolic links.");

        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "root");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(Path.Combine(target, "data"));
        File.WriteAllText(Path.Combine(target, ManifestName), Manifest);
        File.WriteAllText(Path.Combine(target, Resource), Data);
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var reader = new ExtensionPackageReader(root, validator);
        var registry = new ExtensionCandidateRegistry(reader);
        var initial = registry.Scan();
        var previous = initial.Find(Id) ?? throw new InvalidOperationException(initial.Failures.GetValueOrDefault(Id));
        var candidateLink = Path.Combine(root, "linked");
        var rootLink = Path.Combine(temp.Path, "root-linked");
        var links = new List<string>();
        try
        {
            try
            {
                Directory.CreateSymbolicLink(candidateLink, target);
                links.Add(candidateLink);
                Directory.CreateSymbolicLink(rootLink, root);
                links.Add(rootLink);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or PlatformNotSupportedException or System.Security.SecurityException)
            {
                throw new InvalidOperationException(
                    "Extension reparse-point check could not create symbolic links: " + error.Message, error);
            }

            Expect((File.GetAttributes(candidateLink) & FileAttributes.ReparsePoint) != 0 &&
                (File.GetAttributes(rootLink) & FileAttributes.ReparsePoint) != 0,
                "Created symbolic links must expose the reparse-point attribute.");
            var scanned = registry.Scan();
            var linked = scanned.Candidates.SingleOrDefault(candidate => candidate.PackageDirectory == "linked");
            Expect(scanned.Failure is null && linked is not null && linked.Snapshot is null &&
                linked.Failure == "扩展路径不允许重解析点。" &&
                scanned.Find(Id)?.Resources[Resource].Aliases.Single() == "示例" &&
                previous.Resources[Resource].Aliases.Single() == "示例",
                "Discovery must reject a linked candidate and keep the confirmed package intact.");
            var fallback = reader.Check(Id, ["linked"], previous);
            Expect(ReferenceEquals(fallback.Enabled, previous) && fallback.Failure == "扩展路径不允许重解析点。",
                "Check must reject a linked candidate and retain the same-ID snapshot.");
            var linkedRoot = new ExtensionPackageReader(rootLink, validator).Discover();
            Expect(linkedRoot.Failure == "扩展路径不允许重解析点。" && linkedRoot.Candidates.IsEmpty,
                "Discovery must reject a root path that is itself a reparse point.");
        }
        finally
        {
            foreach (var link in links)
            {
                try { Directory.Delete(link); }
                catch { }
            }
        }
    }

    public static void CheckUpdates()
    {
        using var temp = new TempDirectory();
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var reader = new ExtensionPackageReader(temp.Path, validator);
        var oldDirectory = Path.Combine(temp.Path, "old");
        var staged = Path.Combine(temp.Path, "new");
        Directory.CreateDirectory(Path.Combine(oldDirectory, "data"));
        Directory.CreateDirectory(Path.Combine(staged, "data"));
        File.WriteAllText(Path.Combine(oldDirectory, ManifestName), Manifest);
        File.WriteAllText(Path.Combine(oldDirectory, Resource), Data);
        var first = reader.Check(Id, ["old", "new"], null);
        Expect(first.Enabled is null && first.Failure is not null, "A first conflict must not select a package.");
        var accepted = reader.Check(Id, ["old"], null);
        var previous = accepted.Enabled ?? throw new InvalidOperationException(accepted.Failure);
        void Retained(ExtensionDecision decision, string scenario) => Expect(
            ReferenceEquals(previous, decision.Enabled) && !string.IsNullOrEmpty(decision.Failure), scenario);
        var wrongTarget = previous with { Manifest = previous.Manifest with { Id = "other.id" } };
        var wrongTargetDecision = reader.Check(Id, ["old"], wrongTarget);
        Expect(wrongTargetDecision.Enabled is null && !string.IsNullOrEmpty(wrongTargetDecision.Failure),
            "A previous snapshot for another ID must be rejected without leaking it.");

        Retained(reader.Check(Id, ["old", "new"], previous), "Ambiguous upgrade");
        Retained(reader.Check(Id, ["../old"], previous), "Invalid package folder");
        Retained(reader.Check(Id, ["new"], previous), "Missing manifest");
        var manifestPath = Path.Combine(staged, ManifestName);
        var resourcePath = Path.Combine(staged, Resource);
        var next = Manifest.Replace("1.0.0", "1.1.0");
        File.WriteAllText(manifestPath, next.Replace(Id, "another.id"));
        File.WriteAllText(resourcePath, Data);
        Retained(reader.Check(Id, ["new"], previous), "Wrong update ID");
        File.WriteAllText(manifestPath, next.Replace("2.0.0", "3.0.0"));
        Retained(reader.Check(Id, ["new"], previous), "Incompatible host");
        File.WriteAllText(manifestPath, next.PadRight(MaxManifestBytes + 1));
        Retained(reader.Check(Id, ["new"], previous), "Oversized manifest file");
        File.WriteAllText(manifestPath, next);
        File.WriteAllText(resourcePath, "{");
        Retained(reader.Check(Id, ["new"], previous), "Malformed resource");
        const string updatedData = """{"aliases":["new"]}""";
        File.WriteAllBytes(resourcePath, Bytes(updatedData.PadRight(MaxResourceBytes + 1)));
        Retained(reader.Check(Id, ["new"], previous), "Oversized resource file");

        var files = Enumerable.Range(0, MaxTotalResourceBytes / MaxResourceBytes).Select(i => $"data/{i}.json").ToArray();
        var full = Bytes(updatedData.PadRight(MaxResourceBytes));
        foreach (var file in files) File.WriteAllBytes(Path.Combine(staged, file), full);
        void UseFiles(IEnumerable<string> names) => File.WriteAllText(manifestPath, WithResources(next, names));
        UseFiles([files[0], "data/missing.json"]);
        Retained(reader.Check(Id, ["new"], previous), "Missing last resource");
        File.WriteAllText(resourcePath, Data);
        UseFiles(files.Append(Resource));
        Retained(reader.Check(Id, ["new"], previous), "Aggregate resource budget");
        UseFiles(files);
        var upgraded = reader.Check(Id, ["new"], previous);
        Expect(upgraded.Failure is null && upgraded.Enabled is { } enabled && enabled.PackageDirectory == "new" &&
            enabled.Manifest.PackageVersion == new Version(1, 1, 0) && enabled.Resources[files[0]].Aliases.Single() == "new",
            "A complete staged update exactly at the byte limit must succeed.");
        Expect(previous.Resources[Resource].Aliases.Single() == "示例" && previous.PackageDirectory == "old",
            "In-flight calls must retain their previous snapshot.");

        CheckHandleValidationRegressions();
        CheckPreflightProjection();
        CheckScanLimitsAndCancellation();
        CheckInPlaceRecovery(reader, temp.Path);
        CheckCandidates();
    }

    private static void CheckHandleValidationRegressions()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP Extension handle validation regressions: Windows handles are required.");
            return;
        }

        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "root");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(outside, "data"));
        File.WriteAllText(Path.Combine(outside, ManifestName), Manifest);
        File.WriteAllText(Path.Combine(outside, Resource), """{"aliases":["外部"]}""");

        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var reader = new ExtensionPackageReader(root, validator);

        var normal = Path.Combine(root, "normal");
        Directory.CreateDirectory(Path.Combine(normal, "data"));
        File.WriteAllText(Path.Combine(normal, ManifestName), Manifest);
        File.WriteAllText(Path.Combine(normal, Resource), Data);
        var accepted = reader.Check(Id, ["normal"], null);
        Expect(accepted.Failure is null && accepted.Enabled?.Resources[Resource].Aliases.Single() == "示例",
            "A normal package under the validated root must remain readable.");
        var previous = accepted.Enabled ?? throw new InvalidOperationException(accepted.Failure);

        using (var locked = new FileStream(Path.Combine(normal, Resource), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = reader.Check(Id, ["normal"], previous);
            Expect(!string.IsNullOrEmpty(blocked.Failure) && ReferenceEquals(blocked.Enabled, previous),
                "A package whose resource handle cannot be opened must be rejected without losing the snapshot.");
        }

        var manifestPackage = Path.Combine(root, "manifest-link");
        Directory.CreateDirectory(Path.Combine(manifestPackage, "data"));
        File.WriteAllText(Path.Combine(manifestPackage, Resource), Data);
        if (TryCreateFileSymbolicLink(Path.Combine(manifestPackage, ManifestName),
                Path.Combine(outside, ManifestName), "manifest symbolic link"))
        {
            var rejected = reader.Check(Id, ["manifest-link"], previous);
            Expect(rejected.Failure == "扩展路径不允许重解析点。" && ReferenceEquals(rejected.Enabled, previous),
                "A linked manifest must be rejected before reading its target.");
        }

        var resourcePackage = Path.Combine(root, "resource-link");
        Directory.CreateDirectory(Path.Combine(resourcePackage, "data"));
        File.WriteAllText(Path.Combine(resourcePackage, ManifestName), Manifest);
        if (TryCreateFileSymbolicLink(Path.Combine(resourcePackage, Resource),
                Path.Combine(outside, Resource), "resource symbolic link"))
        {
            var rejected = reader.Check(Id, ["resource-link"], previous);
            Expect(rejected.Failure == "扩展路径不允许重解析点。" && ReferenceEquals(rejected.Enabled, previous),
                "A linked resource must be rejected before reading its target.");
        }

        var linkedPackage = Path.Combine(root, "linked-package");
        if (TryCreateDirectorySymbolicLink(linkedPackage, outside, "package symbolic link"))
        {
            var rejected = reader.Check(Id, ["linked-package"], previous);
            Expect(rejected.Failure == "扩展路径不允许重解析点。" && ReferenceEquals(rejected.Enabled, previous),
                "A package directory that is a symbolic link must be rejected.");
        }

        var junctionPackage = Path.Combine(root, "junction-package");
        if (TryCreateJunction(junctionPackage, outside, "package junction"))
        {
            var rejected = reader.Check(Id, ["junction-package"], previous);
            Expect(rejected.Failure == "扩展路径不允许重解析点。" && ReferenceEquals(rejected.Enabled, previous),
                "A package directory that is a junction must be rejected.");
        }

        var linkedDataPackage = Path.Combine(root, "linked-data");
        Directory.CreateDirectory(linkedDataPackage);
        File.WriteAllText(Path.Combine(linkedDataPackage, ManifestName), Manifest);
        if (TryCreateDirectorySymbolicLink(Path.Combine(linkedDataPackage, "data"),
                Path.Combine(outside, "data"), "resource directory symbolic link"))
        {
            var rejected = reader.Check(Id, ["linked-data"], previous);
            Expect(rejected.Failure == "扩展路径不允许重解析点。" && ReferenceEquals(rejected.Enabled, previous),
                "A linked directory inside a package must be rejected before reading outside-root resources.");
        }

        var junctionDataPackage = Path.Combine(root, "junction-data");
        Directory.CreateDirectory(junctionDataPackage);
        File.WriteAllText(Path.Combine(junctionDataPackage, ManifestName), Manifest);
        if (TryCreateJunction(Path.Combine(junctionDataPackage, "data"),
                Path.Combine(outside, "data"), "resource directory junction"))
        {
            var rejected = reader.Check(Id, ["junction-data"], previous);
            Expect(rejected.Failure == "扩展路径不允许重解析点。" && ReferenceEquals(rejected.Enabled, previous),
                "A junction inside a package must be rejected before reading outside-root resources.");
        }

        CheckReplacementDuringRead(reader, root, outside, temp.Path);
    }

    private static void CheckReplacementDuringRead(ExtensionPackageReader reader, string root, string outside,
        string temp)
    {
        var package = Path.Combine(root, "race");
        var resource = Path.Combine(package, Resource);
        Directory.CreateDirectory(Path.Combine(package, "data"));
        File.WriteAllText(Path.Combine(package, ManifestName), Manifest);
        File.WriteAllText(resource, """{"aliases":["内部"]}""");

        var probe = Path.Combine(temp, "replacement-probe");
        if (!TryCreateFileSymbolicLink(probe, Path.Combine(outside, Resource), "replacement probe symbolic link"))
            return;
        File.Delete(probe);

        var stop = 0;
        var linked = 0;
        var outsideResource = Path.Combine(outside, Resource);
        var writer = Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                try
                {
                    if (File.Exists(resource) &&
                        (File.GetAttributes(resource) & FileAttributes.ReparsePoint) == 0)
                        File.Delete(resource);
                    if (!File.Exists(resource))
                    {
                        File.CreateSymbolicLink(resource, outsideResource);
                        Interlocked.Increment(ref linked);
                        Thread.Sleep(2);
                        continue;
                    }
                    File.Delete(resource);
                    File.WriteAllText(resource, """{"aliases":["内部"]}""");
                    Thread.Sleep(1);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(1);
                }
            }
        });

        var sawLinkRejection = false;
        var sawOutsideData = false;
        for (var index = 0; index < 3000 && !sawLinkRejection; index++)
        {
            var decision = reader.Check(Id, ["race"], null);
            if (decision.Enabled is { } snapshot &&
                snapshot.Resources[Resource].Aliases.Single() == "外部")
                sawOutsideData = true;
            if (decision.Failure == "扩展路径不允许重解析点。") sawLinkRejection = true;
        }
        Volatile.Write(ref stop, 1);
        writer.Wait();

        Expect(!sawOutsideData, "A concurrent link replacement must never expose outside-root resource data.");
        Expect(linked > 0 && sawLinkRejection,
            "Replacing a resource with a link during reads must be rejected.");
    }

    private static bool TryCreateFileSymbolicLink(string link, string target, string label)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) return true;
            throw new InvalidOperationException(label + " was created without a reparse point.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or System.Security.SecurityException)
        {
            if (File.Exists(link) || Directory.Exists(link))
                throw new InvalidOperationException(label + " creation failed after creating a path: " + error.Message,
                    error);
            Console.WriteLine("SKIP Extension handle validation (" + label + "): " + error.Message);
            return false;
        }
    }

    private static bool TryCreateDirectorySymbolicLink(string link, string target, string label)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) return true;
            throw new InvalidOperationException(label + " was created without a reparse point.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException or System.Security.SecurityException)
        {
            if (File.Exists(link) || Directory.Exists(link))
                throw new InvalidOperationException(label + " creation failed after creating a path: " + error.Message,
                    error);
            Console.WriteLine("SKIP Extension handle validation (" + label + "): " + error.Message);
            return false;
        }
    }

    private static bool TryCreateJunction(string link, string target, string label)
    {
        try
        {
            var start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("/d");
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(target);
            using var process = Process.Start(start) ??
                throw new PlatformNotSupportedException("cmd.exe could not be started.");
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
            {
                if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) return true;
                throw new InvalidOperationException(label + " was created without a reparse point.");
            }
            if (File.Exists(link) || Directory.Exists(link))
                throw new InvalidOperationException(label + " creation failed after creating a path: " + output);
            Console.WriteLine("SKIP Extension handle validation (" + label + "): " + output.Trim());
            return false;
        }
        catch (Exception error) when (error is Win32Exception or PlatformNotSupportedException
            or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (File.Exists(link) || Directory.Exists(link))
                throw new InvalidOperationException(label + " creation failed after creating a path: " + error.Message,
                    error);
            Console.WriteLine("SKIP Extension handle validation (" + label + "): " + error.Message);
            return false;
        }
    }

    private static void CheckInPlaceRecovery(ExtensionPackageReader reader, string root)
    {
        const string folder = "candidate";
        const string otherId = "demo.other";
        var directory = Path.Combine(root, folder);
        Directory.CreateDirectory(Path.Combine(directory, "data"));
        var manifestPath = Path.Combine(directory, ManifestName);
        var resourcePath = Path.Combine(directory, Resource);
        var manifest = AddField("\"optionalCapabilities\":[\"script.fields\"]");

        static EnabledExtension ExpectSuccess(ExtensionDecision decision, string id, string alias, string status)
        {
            var snapshot = decision.Enabled ?? throw new InvalidOperationException(decision.Failure);
            var data = snapshot.Resources[Resource];
            Expect(decision.Failure is null && snapshot.Manifest.Id == id &&
                data.Aliases.Single() == alias && data.Fields["status"] == status,
                $"Expected the current alias and field label for {id}: {alias}, {status}.");
            return snapshot;
        }

        File.WriteAllText(manifestPath, manifest);
        File.WriteAllText(resourcePath, """{"aliases":["旧别名"],"fields":{"status":"旧状态"}}""");
        var previous = ExpectSuccess(reader.Check(Id, [folder], null), Id, "旧别名", "旧状态");

        File.WriteAllText(resourcePath, "{");
        var failed = reader.Check(Id, [folder], previous);
        Expect(!string.IsNullOrWhiteSpace(failed.Failure), "An in-place resource failure must report a reason.");
        var retained = failed.Enabled ?? throw new InvalidOperationException($"Missing fallback for {Id}: {failed.Failure}");
        Expect(retained.Manifest.Id == Id, "The fallback must belong to the requested ID.");
        var retainedData = retained.Resources[Resource];
        Expect(retainedData.Aliases.Single() == "旧别名", "The failed decision must retain the original alias.");
        Expect(retainedData.Fields["status"] == "旧状态", "The failed decision must retain the original field label.");

        File.WriteAllText(manifestPath, manifest.Replace(Id, otherId));
        var wrongPrevious = reader.Check(otherId, [folder], previous);
        Expect(!string.IsNullOrWhiteSpace(wrongPrevious.Failure) && wrongPrevious.Enabled is null,
            "A different ID in the same directory must not inherit the previous snapshot.");
        var noPrevious = reader.Check(otherId, [folder], null);
        Expect(!string.IsNullOrWhiteSpace(noPrevious.Failure) && noPrevious.Enabled is null,
            "A broken first read must not recover another ID's snapshot by directory.");

        File.WriteAllText(resourcePath, """{"aliases":["另一别名"],"fields":{"status":"另一状态"}}""");
        ExpectSuccess(reader.Check(otherId, [folder], null), otherId, "另一别名", "另一状态");
        File.WriteAllText(manifestPath, manifest);
        File.WriteAllText(resourcePath, """{"aliases":["新别名"],"fields":{"status":"新状态"}}""");
        ExpectSuccess(reader.Check(Id, [folder], retained), Id, "新别名", "新状态");
    }

    private static void CheckPreflightProjection()
    {
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var manifest = validator.ReadDataPack(Bytes(Manifest));
        var resources = System.Collections.Immutable.ImmutableDictionary<string, ExtensionResource>.Empty
            .Add(Resource, ExtensionManifestValidator.ReadResource(manifest, Bytes(Data)));
        var enabled = new EnabledExtension("alpha", manifest, resources);
        var row = new ExtensionCandidateReport("alpha", manifest, enabled, null);
        var empty = ExtensionRegistrySnapshot.Empty;
        var accepted = empty with { Candidates = [row], Confirmed = empty.Confirmed.Add(Id, enabled) };
        var good = ExtensionPreflightProjection.BuildExtensionPreflightView(accepted, Host);
        Expect(good.Status == ExtensionPreflightProjection.ExtensionPreflightViewStatus.Passed &&
            good.Rows.Single().Status == ExtensionPreflightProjection.ExtensionPreflightRowStatus.Passed &&
            good.Rows.Single().ResourceDetails.Single().Aliases == "示例", "Passing UI rows must display the actual captured data.");
        var failed = accepted with
        {
            Candidates = [row with { Snapshot = null, Failure = "broken" }],
            Failures = empty.Failures.Add(Id, "broken"),
        };
        var warning = ExtensionPreflightProjection.BuildExtensionPreflightView(failed, Host);
        Expect(warning.Status == ExtensionPreflightProjection.ExtensionPreflightViewStatus.Warning &&
            warning.Rows.Single().Status == ExtensionPreflightProjection.ExtensionPreflightRowStatus.FailedWithRetainedSnapshot &&
            warning.Rows.Single().RetainedPackageDirectory == "alpha", "Same-ID fallback must never count as a current pass.");
        var conflict = empty with { Candidates = [row, row with { PackageDirectory = "beta" }] };
        var rejected = ExtensionPreflightProjection.BuildExtensionPreflightView(conflict, Host);
        Expect(rejected.Status == ExtensionPreflightProjection.ExtensionPreflightViewStatus.Failed && rejected.Rows.Count == 2 &&
            rejected.Rows.All(entry => entry.Status == ExtensionPreflightProjection.ExtensionPreflightRowStatus.Failed),
            "Two new candidates for the same ID must be displayed as two failed rows.");
        var unidentified = empty with { Candidates = [new ExtensionCandidateReport("unknown", null, null, "unknown")] };
        var unknown = ExtensionPreflightProjection.BuildExtensionPreflightView(unidentified, Host);
        Expect(unknown.Status == ExtensionPreflightProjection.ExtensionPreflightViewStatus.Failed &&
            unknown.Rows.Single().Status == ExtensionPreflightProjection.ExtensionPreflightRowStatus.Unrecognized,
            "Candidates without a stable ID must not be rendered as a success.");
        var rootFailure = ExtensionPreflightProjection.BuildExtensionPreflightView(failed with { Candidates = [], Failure = "root" }, Host);
        Expect(rootFailure.Status == ExtensionPreflightProjection.ExtensionPreflightViewStatus.Failed &&
            rootFailure.Rows.Single().Status == ExtensionPreflightProjection.ExtensionPreflightRowStatus.FailedWithRetainedSnapshot,
            "A failed root scan must be shown as failed even if there is a retained row.");
        Expect(ExtensionPreflightProjection.BuildExtensionPreflightView(empty, Host).Status ==
            ExtensionPreflightProjection.ExtensionPreflightViewStatus.Empty, "An empty root must not count as a pass.");
    }

    private static void CheckScanLimitsAndCancellation()
    {
        using var temp = new TempDirectory();
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var reader = new ExtensionPackageReader(temp.Path, validator);
        var registry = new ExtensionCandidateRegistry(reader);
        var valid = Path.Combine(temp.Path, "valid");
        Directory.CreateDirectory(Path.Combine(valid, "data"));
        File.WriteAllText(Path.Combine(valid, ManifestName), Manifest);
        File.WriteAllText(Path.Combine(valid, Resource), Data);
        for (var index = 1; index < MaxCandidateDirectories; index++)
            Directory.CreateDirectory(Path.Combine(temp.Path, $"pack-{index}"));
        var exact = registry.Scan();
        Expect(exact.Failure is null && exact.Candidates.Length == MaxCandidateDirectories &&
            exact.Find(Id) is not null, "The candidate limit must be inclusive.");
        Directory.CreateDirectory(Path.Combine(temp.Path, "overflow"));
        var overflow = registry.Scan();
        Expect(overflow.Failure is not null && overflow.Candidates.IsEmpty &&
            ReferenceEquals(overflow.Find(Id), exact.Find(Id)), "An overflow must reject the entire scan and preserve confirmed data.");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            registry.Scan(cancel.Token);
            throw new InvalidOperationException("A cancelled scan returned a result.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancel.Token)
        {
            Expect(ReferenceEquals(overflow, registry.Snapshot), "Cancellation must not publish a new snapshot.");
        }

        Directory.Delete(Path.Combine(temp.Path, "overflow"));
        var retained = exact.Find(Id)!;
        var full = exact with
        {
            Confirmed = Enumerable.Range(0, MaxRetainedSnapshots).ToImmutableDictionary(
                index => $"previous.{index}", index => retained with
                { Manifest = retained.Manifest with { Id = $"previous.{index}" } }, StringComparer.Ordinal)
        };
        var fullRegistry = new ExtensionCandidateRegistry(reader, full);
        Expect(fullRegistry.Check(Id, ["valid"]).Failure is not null &&
            ReferenceEquals(fullRegistry.Snapshot, full), "A full retained cache refuses new identities.");
        var newScan = fullRegistry.Scan();
        Expect(newScan.Failure is not null && ReferenceEquals(newScan.Confirmed, full.Confirmed) &&
            newScan.Find(Id) is null && newScan.Confirmed.Count == MaxRetainedSnapshots,
            "New scans cannot accumulate another retained identity or partially commit a candidate.");
    }

    private static void CheckCandidates()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "root");
        Directory.CreateDirectory(root);
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var reader = new ExtensionPackageReader(root, validator);
        var registry = new ExtensionCandidateRegistry(reader);
        var alpha = Path.Combine(root, "alpha");
        var other = Path.Combine(root, "other");
        var alphaManifestPath = Path.Combine(alpha, ManifestName);
        var alphaResourcePath = Path.Combine(alpha, Resource);
        var otherManifestPath = Path.Combine(other, ManifestName);
        var otherResourcePath = Path.Combine(other, Resource);
        Directory.CreateDirectory(Path.Combine(alpha, "data"));
        Directory.CreateDirectory(Path.Combine(other, "data"));
        var alphaManifest = AddField("\"optionalCapabilities\":[\"script.fields\"]");
        File.WriteAllText(alphaManifestPath, alphaManifest);
        File.WriteAllText(alphaResourcePath, """{"aliases":["旧别名"],"fields":{"status":"旧状态"}}""");
        File.WriteAllText(otherManifestPath, Manifest.Replace(Id, "demo.other"));
        File.WriteAllText(otherResourcePath, """{"aliases":["其他别名"]}""");

        var initial = registry.Scan();
        Expect(initial.Failure is null && initial.Failures.IsEmpty && initial.Candidates.Length == 2 &&
            initial.Confirmed.Count == 2 &&
            initial.Find(Id)?.Resources[Resource].Aliases.Single() == "旧别名" &&
            initial.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他别名",
            "Discovery must index valid data packs by stable ID.");

        File.WriteAllText(alphaManifestPath, alphaManifest.Replace("1.0.0", "1.0"));
        var earlyRejected = registry.Scan();
        var earlyCandidate = earlyRejected.Candidates.Single(candidate => candidate.PackageDirectory == "alpha");
        Expect(earlyRejected.Failure is null &&
            earlyRejected.Failures.TryGetValue(Id, out var earlyFailure) &&
            earlyFailure == "版本必须包含主、次和修订三个数字。" &&
            earlyCandidate.ExtensionId == Id && earlyCandidate.Snapshot is null &&
            earlyCandidate.Failure == earlyFailure &&
            ReferenceEquals(earlyRejected.Find(Id), initial.Find(Id)),
            "An early version rejection must keep the stable ID, exact reason and same-ID snapshot.");
        File.WriteAllText(alphaManifestPath, alphaManifest);

        File.WriteAllText(alphaResourcePath, "{");
        File.WriteAllText(otherResourcePath, """{"aliases":["其他更新"]}""");
        var failed = registry.Scan();
        Expect(failed.Failure is null && failed.Failures.ContainsKey(Id) &&
            ReferenceEquals(initial.Find(Id), failed.Find(Id)) &&
            failed.Find(Id)?.Resources[Resource].Aliases.Single() == "旧别名" &&
            failed.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新" &&
            initial.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他别名",
            "A failed candidate must retain only its same-ID snapshot and must not freeze other IDs or mutate old snapshots.");

        var fresh = new ExtensionCandidateRegistry(reader);
        var cross = fresh.Check(Id, ["other"]);
        Expect(cross.Enabled is null && !string.IsNullOrEmpty(cross.Failure) &&
            fresh.Snapshot.Find(Id) is null && fresh.Snapshot.Find("demo.other") is null,
            "A candidate for another stable ID must not inherit or populate a snapshot.");

        File.WriteAllText(alphaManifestPath, alphaManifest.Replace(Id, "demo.other"));
        var retained = registry.Check(Id, ["alpha"]);
        Expect(!string.IsNullOrEmpty(retained.Failure) && ReferenceEquals(retained.Enabled, failed.Find(Id)) &&
            registry.Snapshot.Find(Id)?.Resources[Resource].Aliases.Single() == "旧别名" &&
            registry.Snapshot.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新",
            "A reused directory for another ID must preserve the requested ID's snapshot and the other ID.");

        File.WriteAllText(alphaManifestPath, alphaManifest.Replace("1.0.0", "1.1.0"));
        File.WriteAllText(alphaResourcePath, """{"aliases":["新别名"],"fields":{"status":"新状态"}}""");
        var updated = registry.Scan();
        Expect(updated.Failure is null && !updated.Failures.ContainsKey(Id) &&
            updated.Find(Id)?.Manifest.PackageVersion == new Version(1, 1, 0) &&
            updated.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名" &&
            updated.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新" &&
            failed.Find(Id)?.Resources[Resource].Aliases.Single() == "旧别名",
            "A validated candidate must replace only the same stable ID snapshot.");

        var copy = Path.Combine(root, "copy");
        Directory.CreateDirectory(Path.Combine(copy, "data"));
        File.WriteAllText(Path.Combine(copy, ManifestName), alphaManifest.Replace("1.0.0", "1.2.0"));
        File.WriteAllText(Path.Combine(copy, Resource), """{"aliases":["副本"]}""");
        var ambiguous = registry.Scan();
        Expect(ambiguous.Failure is null && ambiguous.Failures.TryGetValue(Id, out var ambiguousFailure) &&
            ambiguousFailure == "同一扩展 ID 存在多个候选包，请先确认版本。" &&
            ReferenceEquals(ambiguous.Find(Id), updated.Find(Id)) &&
            ambiguous.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名",
            "Multiple candidates for one stable ID must retain that ID's confirmed snapshot.");
        Directory.Delete(copy, true);

        File.WriteAllText(alphaManifestPath,
            alphaManifest.Replace("1.0.0", "1.1.0").Replace("2.0.0", "3.0.0"));
        var hostRejected = registry.Scan();
        var hostCandidate = hostRejected.Candidates.Single(candidate => candidate.PackageDirectory == "alpha");
        Expect(hostRejected.Failure is null &&
            hostRejected.Failures.TryGetValue(Id, out var hostFailure) &&
            hostFailure == "当前宿主版本低于扩展要求。" &&
            hostCandidate.ExtensionId == Id && hostCandidate.Snapshot is null &&
            hostCandidate.Failure == "当前宿主版本低于扩展要求。" &&
            ReferenceEquals(hostRejected.Find(Id), updated.Find(Id)) &&
            hostRejected.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名",
            "Host-version rejection must keep the real ID, concrete failure and same-ID snapshot.");

        File.WriteAllText(alphaManifestPath,
            alphaManifest.Replace("1.0.0", "1.1.0").Replace("\"contractMajor\":1", "\"contractMajor\":2"));
        var contractRejected = registry.Scan();
        var contractCandidate = contractRejected.Candidates.Single(candidate => candidate.PackageDirectory == "alpha");
        Expect(contractRejected.Failure is null &&
            contractRejected.Failures.TryGetValue(Id, out var contractFailure) &&
            contractFailure == "扩展契约主版本不兼容。" &&
            contractCandidate.ExtensionId == Id && contractCandidate.Snapshot is null &&
            contractCandidate.Failure == "扩展契约主版本不兼容。" &&
            ReferenceEquals(contractRejected.Find(Id), updated.Find(Id)) &&
            contractRejected.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新",
            "Contract rejection must keep the real ID, concrete failure and same-ID snapshot.");

        File.WriteAllText(alphaManifestPath, alphaManifest.Replace("1.0.0", "1.1.0"));

        var builtIn = Path.Combine(root, "builtin");
        var future = Path.Combine(root, "future");
        var invalidFolder = Path.Combine(root, "bad folder");
        foreach (var directory in new[] { builtIn, future, invalidFolder })
        {
            Directory.CreateDirectory(Path.Combine(directory, "data"));
            File.WriteAllText(Path.Combine(directory, Resource), Data);
        }
        var builtInId = BuiltIns()[0].Id;
        File.WriteAllText(Path.Combine(builtIn, ManifestName), Manifest.Replace(Id, builtInId));
        File.WriteAllText(Path.Combine(future, ManifestName),
            Manifest.Replace(Id, "demo.future").Replace("2.0.0", "3.0.0"));
        File.WriteAllText(Path.Combine(invalidFolder, ManifestName), Manifest.Replace(Id, "demo.bad"));
        var rejected = registry.Scan();
        var builtInCandidate = rejected.Candidates.Single(candidate => candidate.PackageDirectory == "builtin");
        var futureCandidate = rejected.Candidates.Single(candidate => candidate.PackageDirectory == "future");
        var folderCandidate = rejected.Candidates.Single(candidate => candidate.PackageDirectory == "bad folder");
        Expect(rejected.Failure is null && rejected.Failures.Count == 2 && !rejected.Failures.ContainsKey(Id) &&
            rejected.Candidates.Length == 5 &&
            rejected.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名" &&
            rejected.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新" &&
            rejected.Candidates.Count(candidate => candidate.Snapshot is null && candidate.Failure is not null) == 3 &&
            builtInCandidate.ExtensionId == builtInId && builtInCandidate.Snapshot is null &&
            builtInCandidate.Failure == "数据包不能覆盖内置扩展。" &&
            rejected.Failures.TryGetValue(builtInId, out var builtInFailure) &&
            builtInFailure == "数据包不能覆盖内置扩展。" &&
            futureCandidate.ExtensionId == "demo.future" && futureCandidate.Snapshot is null &&
            futureCandidate.Failure == "当前宿主版本低于扩展要求。" &&
            rejected.Failures.TryGetValue("demo.future", out var futureFailure) &&
            futureFailure == "当前宿主版本低于扩展要求。" &&
            folderCandidate.ExtensionId is null && folderCandidate.Failure == "扩展包目录名无效。" &&
            rejected.Find("demo.future") is null,
            "Built-in collisions, host/contract rejections and unsafe directories must keep real IDs and concrete reasons.");

        Directory.Delete(other, true);
        var missing = registry.Scan();
        Expect(missing.Failure is null &&
            missing.Failures.TryGetValue("demo.other", out var missingOtherFailure) &&
            missingOtherFailure == "未发现该扩展 ID 的候选包，保留上次确认的快照。" &&
            ReferenceEquals(missing.Find("demo.other"), rejected.Find("demo.other")) &&
            missing.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新",
            "A missing candidate must retain the same ID's last confirmed snapshot.");

        var baseline = missing;
        var savedRoot = Path.Combine(temp.Path, "root-backup");
        Directory.Move(root, savedRoot);
        var missingRoot = registry.Scan();
        var missingRootFailure = missingRoot.Failure;
        Expect(!string.IsNullOrEmpty(missingRootFailure) && missingRoot.Candidates.IsEmpty &&
            missingRoot.Failures.Count == baseline.Confirmed.Count &&
            missingRoot.Failures.TryGetValue(Id, out var missingIdFailure) &&
            missingIdFailure == missingRootFailure &&
            missingRoot.Failures.TryGetValue("demo.other", out var retainedOtherFailure) &&
            retainedOtherFailure == missingRootFailure &&
            ReferenceEquals(missingRoot.Find(Id), baseline.Find(Id)) &&
            ReferenceEquals(missingRoot.Find("demo.other"), baseline.Find("demo.other")) &&
            missingRoot.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名" &&
            missingRoot.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新" &&
            baseline.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名" &&
            baseline.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新",
            "A missing extension root must report failure while retaining every confirmed snapshot reference and content.");

        File.WriteAllText(root, "not a directory");
        var wrongRoot = registry.Scan();
        var wrongRootFailure = wrongRoot.Failure;
        Expect(!string.IsNullOrEmpty(wrongRootFailure) && wrongRoot.Candidates.IsEmpty &&
            wrongRoot.Failures.Count == baseline.Confirmed.Count &&
            wrongRoot.Failures.TryGetValue(Id, out var wrongIdFailure) &&
            wrongIdFailure == wrongRootFailure &&
            wrongRoot.Failures.TryGetValue("demo.other", out var wrongOtherFailure) &&
            wrongOtherFailure == wrongRootFailure &&
            ReferenceEquals(wrongRoot.Find(Id), baseline.Find(Id)) &&
            ReferenceEquals(wrongRoot.Find("demo.other"), baseline.Find("demo.other")) &&
            wrongRoot.Find(Id)?.Resources[Resource].Aliases.Single() == "新别名" &&
            wrongRoot.Find("demo.other")?.Resources[Resource].Aliases.Single() == "其他更新",
            "A non-directory extension root must report failure while retaining every confirmed snapshot reference and content.");

        File.Delete(root);
        Directory.Move(savedRoot, root);
        CheckConcurrentSnapshots();
    }

    private static void CheckConcurrentSnapshots()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "root");
        var alpha = Path.Combine(root, "alpha");
        var other = Path.Combine(root, "other");
        Directory.CreateDirectory(Path.Combine(alpha, "data"));
        Directory.CreateDirectory(Path.Combine(other, "data"));
        var manifestPath = Path.Combine(alpha, ManifestName);
        var resourcePath = Path.Combine(alpha, Resource);
        File.WriteAllText(manifestPath, Manifest);
        File.WriteAllText(resourcePath, """{"aliases":["初始值"]}""");
        File.WriteAllText(Path.Combine(other, ManifestName), Manifest.Replace(Id, "demo.other"));
        File.WriteAllText(Path.Combine(other, Resource), """{"aliases":["其他值"]}""");
        var validator = new ExtensionManifestValidator(Host, BuiltIns());
        var registry = new ExtensionCandidateRegistry(new ExtensionPackageReader(root, validator));
        var initial = registry.Scan();
        var initialSnapshot = initial.Find(Id) ?? throw new InvalidOperationException(initial.Failures.GetValueOrDefault(Id));
        var observations = new ConcurrentBag<(
            ExtensionRegistrySnapshot Snapshot, EnabledExtension Enabled, string Alias)>();
        using var start = new ManualResetEventSlim(false);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            start.Wait();
            for (var index = 0; index < 200; index++)
            {
                var snapshot = registry.Snapshot;
                var enabled = snapshot.Find(Id) ?? throw new InvalidOperationException("Snapshot lost the confirmed ID.");
                var alias = enabled.Resources[Resource].Aliases.Single();
                Expect(alias is "初始值" or "并发甲" or "并发乙", "Snapshot read observed partial data.");
                observations.Add((snapshot, enabled, alias));
            }
        })).ToArray();
        var writer = Task.Run(() =>
        {
            start.Wait();
            for (var index = 0; index < 80; index++)
            {
                var alias = index % 2 == 0 ? "并发甲" : "并发乙";
                File.WriteAllText(resourcePath, JsonSerializer.Serialize(new { aliases = new[] { alias } }));
                if (index % 2 == 0)
                {
                    var decision = registry.Check(Id, ["alpha"]);
                    Expect(decision.Failure is null && decision.Enabled?.Resources[Resource].Aliases.Single() == alias,
                        "Concurrent Check replacement failed: " + decision.Failure);
                }
                else
                {
                    var snapshot = registry.Scan();
                    Expect(snapshot.Failure is null && snapshot.Find(Id)?.Resources[Resource].Aliases.Single() == alias,
                        "Concurrent Scan replacement failed: " + snapshot.Failure);
                }
                Thread.Yield();
            }
        });
        start.Set();
        Task.WaitAll(readers.Append(writer).ToArray());
        var final = registry.Snapshot;
        var finalSnapshot = final.Find(Id) ?? throw new InvalidOperationException("Final snapshot lost the confirmed ID.");
        Expect(!ReferenceEquals(initialSnapshot, finalSnapshot) &&
            finalSnapshot.Resources[Resource].Aliases.Single() == "并发乙",
            "Concurrent Scan and Check must publish later snapshots.");
        Expect(observations.Count == 4 * 200, "Every concurrent reader must observe snapshots.");
        foreach (var observation in observations)
        {
            Expect(ReferenceEquals(observation.Snapshot.Find(Id), observation.Enabled) &&
                observation.Enabled.Resources[Resource].Aliases.Single() == observation.Alias,
                "A previously published snapshot changed after a later replacement.");
        }
        Expect(ReferenceEquals(initial.Find(Id), initialSnapshot) &&
            initialSnapshot.Resources[Resource].Aliases.Single() == "初始值",
            "The oldest immutable snapshot changed during replacement.");
    }

    private static void Invalid(Action read, string sample)
    {
        try { read(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted invalid extension input: " + sample);
    }

    private static void Expect(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
