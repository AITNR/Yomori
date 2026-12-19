using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class ScriptVersionChecks
{
    internal static Task Run()
    {
        var catalog = JsonSerializer.Deserialize<LaunchPresetLibrary>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "launch_presets.json")))!;
        var okNames = new Dictionary<string, string>
        {
            ["okww"] = "ok-ww", ["okgi"] = "ok-gi", ["okgf2"] = "ok-gf2", ["oknte"] = "ok-nte",
            ["okef"] = "ok-ef", ["okkes"] = "ok-kes", ["okonmyoji"] = "ok-Onmyoji", ["oketheria"] = "ok-er",
        };
        const string version = "v2.8.1-rc.1";
        var temp = Directory.CreateTempSubdirectory("yomori-script-version-");
        FailureLog.Configure(temp.FullName, Path.Combine(temp.FullName, "emergency"));
        try
        {
            foreach (var project in catalog.Projects)
            {
                var root = Path.Combine(temp.FullName, project.Id);
                var entry = Path.Combine(root, "bin", project.Entries[0]);
                Write(entry, "");
                Write(Path.Combine(root, ScriptInstalledVersion.Marker), $"{project.Id}\nv1.1.0\n");
                var (file, content) = project.Id switch
                {
                    "m7a" => ("assets/config/version.txt", version),
                    "zzz" => ("src/one_dragon/version.py", $"__version__ = '{version}'"),
                    "sra" => ("SRACore/util/const.py", $"VERSION = '{version}'"),
                    "baah" => ("modules/configs/myversion.py", $"myversion = '{version}'"),
                    _ when okNames.ContainsKey(project.Id) => ($"data/apps/{okNames[project.Id]}/app.json",
                        JsonSerializer.Serialize(new { name = okNames[project.Id], current_version = version })),
                    "maaend" or "man" => ("assets/interface.jsonc", JsonSerializer.Serialize(new { name = project.Id, version })),
                    _ when project.Frontend is "mfaa" or "mxu" or "picli" or "mfw" =>
                        ("assets/interface.jsonc", JsonSerializer.Serialize(new { name = project.Id, version })),
                    // Standalone entries without version metadata must use their own download receipt.
                    _ => ("", ""),
                };
                if (file.Length != 0) Write(Path.Combine(root, file), content);
                Check(ScriptInstalledVersion.Read(project, entry) is { CanCompare: true } result
                    && result.Value == (file.Length == 0 ? "v1.1.0" : version), project.Id);
            }

            var maaend = catalog.Projects.Single(project => project.Id == "maaend");
            var maaRoot = Path.Combine(temp.FullName, "maaend");
            var maaEntry = Path.Combine(maaRoot, "bin", maaend.Entries[0]);
            var manifest = Path.Combine(maaRoot, "assets/interface.jsonc");
            Write(manifest, """{"name":"M9A","version":"9.9.0","controller":[],"resource":[]}""");
            Check(ScriptInstalledVersion.Read(maaend, maaEntry)?.Value == "v1.1.0", "Reject mismatched project manifest");
            const string privateText = "never-include-this-invalid-manifest";
            Write(manifest, "{" + privateText);
            Check(ScriptInstalledVersion.Read(maaend, maaEntry)?.Value == "v1.1.0", "Fall back from malformed JSON");
            Write(manifest, new string('x', 512 * 1024 + 1));
            Check(ScriptInstalledVersion.Read(maaend, maaEntry)?.Value == "v1.1.0", "Fall back from oversized manifest");
            var rows = Directory.GetFiles(Path.Combine(temp.FullName, "failures"), "*.log").SelectMany(File.ReadLines).ToArray();
            Check(rows.Count(row => row.Contains("[failure-v1] script-version.parse-manifest ")) == 1,
                "Record corrupt manifest once");
            Check(rows.Count(row => row.Contains("[failure-v1] script-version.file-limit ")) == 1,
                "Record oversized manifest once");
            Check(!rows.Any(row => row.Contains("script-version.read-file ") || row.Contains(privateText) ||
                row.Contains(maaRoot, StringComparison.OrdinalIgnoreCase)), "Optional missing files stay quiet; no paths or JSON");

            var ok = catalog.Projects.Single(project => project.Id == "okww");
            var okRoot = Path.Combine(temp.FullName, "okww");
            var okEntry = Path.Combine(okRoot, "bin", ok.Entries[0]);
            var okRecord = Path.Combine(okRoot, "data/apps/ok-ww/app.json");
            Write(okRecord, """{"name":"ok-ww","current_version":"v2.8.1","current_version_missing":true}""");
            Check(ScriptInstalledVersion.Read(ok, okEntry)?.Value == "v1.1.0", "Reject missing current checkout");
            Write(okRecord, """{"name":"ok-ww","current_version":"123abc7"}""");
            Check(ScriptInstalledVersion.Read(ok, okEntry) is { Value: "123abc7", CanCompare: false }, "Display commit hash");

            var naruto = catalog.Projects.Single(project => project.Id == "man");
            var narutoEntry = Path.Combine(temp.FullName, "MaaAutoNaruto-windows-x86_64-v1.4.19-PiCLI", naruto.Entries[0]);
            Write(narutoEntry, "");
            Check(ScriptInstalledVersion.Read(naruto, narutoEntry) is { Value: "1.4.19", CanCompare: false }, "Versioned folder fallback");
            Check(ScriptInstalledVersion.Read(naruto, narutoEntry + ".missing") is null, "Reject missing entry");

            var baah = catalog.Projects.Single(project => project.Id == "baah");
            Check(ScriptInstalledVersion.NormalizeRelease(baah, "BAAH2.5.16") == "2.5.16", "BAAH release tag");
            Check(ScriptInstalledVersion.Normalize(" v3.4.0-RC.1+build.2 ") == "3.4-rc.1", "Preserve prerelease precedence");
            Check(ScriptInstalledVersion.Normalize("v0.0.0") is null, "Reject source template version");
        }
        finally
        {
            FailureLog.Configure(null);
            temp.Delete(recursive: true);
        }
        return Task.CompletedTask;
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
