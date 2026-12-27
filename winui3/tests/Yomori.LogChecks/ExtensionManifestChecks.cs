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
        ExtensionManifest Parse(string json) => validator.ReadDataPack(Bytes(json));
        var pack = Parse(Manifest);
        Expect(pack.Id == Id && pack.Kind == ExtensionKind.DataPack && pack.PackageVersion == new Version(1, 0, 0)
            && pack.OptionalCapabilities.IsEmpty && pack.Resources.Single() == Resource, "Data pack defaults changed.");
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

        Parse(Manifest.PadRight(MaxManifestBytes));
        Invalid(() => Parse(Manifest.PadRight(MaxManifestBytes + 1)), "Manifest size");
        foreach (var invalid in new[]
        {
            "{}", "[]", "{", """{"fields":{"status":"未声明"}}""", """{"commandLine":"blocked"}""",
            """{"aliases":[1]}""", """{"aliases":["x"],"aliases":["y"]}""", """{"aliases":[{"script":"blocked"}]}""",
            JsonSerializer.Serialize(new { aliases = Enumerable.Repeat("label", MaxEntriesPerResource + 1) }),
        }) Invalid(() => ExtensionManifestValidator.ReadResource(pack, Bytes(invalid)), invalid);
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
