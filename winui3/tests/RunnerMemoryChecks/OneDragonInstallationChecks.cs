using System.IO.Compression;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class OneDragonInstallationChecks
{
    internal static async Task Run()
    {
        var project = LaunchPresetStore.Library.Projects.Single(project => project.Id == "zzz");
        var temp = Directory.CreateTempSubdirectory("yomori-onedragon-");
        try
        {
            var installs = Path.Combine(temp.FullName, "installs");
            var runtime = Write(installs, "OneDragon-RuntimeLauncher.exe", "runtime");
            var sourceLauncher = Write(installs, "archive/wrapper/source/OneDragon-Launcher.exe", "source");
            Write(installs, "archive/wrapper/source/OneDragon-Installer.exe", "installer");
            Write(installs, "archive/wrapper/source/deeper/OneDragon-RuntimeLauncher.exe", "too deep");
            var checkoutRoot = Path.Combine(installs, "source checkout");
            var sourceEntry = Write(checkoutRoot, "src/zzz_od/application/zzz_application_launcher.py", "");
            Write(checkoutRoot, "pyproject.toml", "[project]\nname = 'ZenlessZoneZero-OneDragon'");

            Check(ScriptPackageService.FindEntries(project, installs, includeSubdirectories: false)
                .SequenceEqual(new[] { runtime }), "Ignored nested entries for a non-recursive scan");
            Check(ScriptPackageService.FindEntries(project, installs, includeSubdirectories: true, includeOneDragonSource: true)
                .SequenceEqual(new[] { runtime, sourceLauncher }), "Found both EXE forms and skipped incomplete checkout");

            Write(checkoutRoot, "uv.lock", "");
            Write(checkoutRoot, "src/one_dragon/version.py", "__version__ = 'v0.0.0'");
            Write(checkoutRoot, ScriptInstalledVersion.Marker, "zzz\nv2.6.2\n");
            Check(ScriptPackageService.FindEntries(project, installs, includeSubdirectories: true, includeOneDragonSource: true)
                .SequenceEqual(new[] { runtime, sourceLauncher, sourceEntry }), "Found all three installations with a direct EXE present");
            Check(LaunchPresetStore.BuildProfile(sourceEntry).ExeDirectory == checkoutRoot, "Resolved logs relative to the checkout root");
            Check(ScriptInstalledVersion.Read(project, sourceEntry) is { Value: "v2.6.2", CanCompare: true },
                "Used the package record when the source version was a placeholder");
            var unpackedRoot = Path.Combine(temp.FullName, "ZenlessZoneZero-OneDragon-v2.6.2-Full-Environment");
            var unpackedLauncher = Write(unpackedRoot, "OneDragon-Launcher.exe", "source");
            Write(unpackedRoot, "src/one_dragon/version.py", "__version__ = 'v0.0.0'");
            Check(ScriptInstalledVersion.Read(project, unpackedLauncher) is { Value: "2.6.2", CanCompare: false },
                "Treated a versioned source archive folder as a hint");
            var command = CommandLine.BuildOneDragonSourceCommand(checkoutRoot, true, "-o -c --instance 1,2");
            var args = CommandLine.Split(command.Arguments);
            Check(command.FileName == "uv.exe" && args.Take(5).SequenceEqual(new[] { "run", "--frozen", "--no-sync", "python", "-c" })
                && args[5].Contains("zzz_od.application.zzz_application_launcher", StringComparison.Ordinal)
                && args.Skip(6).SequenceEqual(new[] { "-c", "--instance", "1,2" }), "Passed only source-supported arguments");

            using var release = Release("Installer.exe", "Full.zip", "Full-Environment.zip", "WithRuntime.zip", "WithRuntime-Full.zip");
            Check(SelectPackage(project, release, null)?.Name.EndsWith("-WithRuntime-Full.zip") == true, "Preferred runtime full for new installations");
            var runtimePackage = SelectPackage(project, release, runtime);
            var sourcePackage = SelectPackage(project, release, sourceLauncher);
            Check(runtimePackage?.Name.EndsWith("-WithRuntime-Full.zip") == true, "Selected runtime full for runtime launcher");
            Check(sourcePackage?.Name.EndsWith("-Full-Environment.zip") == true, "Selected source full for source launcher");
            Check(SelectPackage(project, release, sourceEntry) is null, "Kept Git checkouts out of archive updates");
            using var limited = Release("WithRuntime.zip", "Installer.exe");
            Check(SelectPackage(project, limited, runtime)?.Name.EndsWith("-WithRuntime.zip") == true, "Used slim runtime fallback");
            Check(SelectPackage(project, limited, sourceLauncher) is { IsArchive: false }, "Used source installer fallback");
            using var wrongFamily = Release("WithRuntime-Full.zip");
            Check(SelectPackage(project, wrongFamily, sourceLauncher) is null, "Refused a runtime package for an existing source launcher");
            using var sourceOnly = Release("Full.zip");
            Check(SelectPackage(project, sourceOnly, runtime) is null, "Refused a source package for an existing runtime launcher");
            Check(SelectPackage(project, sourceOnly, sourceLauncher)?.Name.EndsWith("-Full.zip") == true,
                "Retained the legacy source full package");

            await CheckOverlayAsync(project, runtimePackage!, runtime, temp.FullName, wrapped: false);
            await CheckOverlayAsync(project, sourcePackage!, sourceLauncher, temp.FullName, wrapped: true);
            CheckRollback(project, runtimePackage!, temp.FullName);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task CheckOverlayAsync(LaunchProject project, ScriptPackageService.Package package,
        string installed, string root, bool wrapped)
    {
        var stage = Directory.CreateDirectory(Path.Combine(root, package.Name + "-stage")).FullName;
        var archive = Path.Combine(stage, package.Name);
        var installedFolder = Path.GetDirectoryName(installed)!;
        var userConfig = Write(installedFolder, "config/local.yml", "user settings");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry((wrapped ? "release/" : "") + Path.GetFileName(installed)).Open());
            writer.Write("updated");
        }

        var destination = Path.Combine(stage, "unpacked");
        var entries = await ScriptPackageService.ExtractAsync(project, package, archive, destination, CancellationToken.None,
            writeVersionMarker: false);
        Check(entries.Count == 1 && Path.GetFileName(entries[0]) == Path.GetFileName(installed), "Discovered the matching EXE in the archive");
        ScriptPackageService.ApplyArchiveUpdate(project, package, destination, installed, stage, CancellationToken.None);
        Check(File.ReadAllText(installed) == "updated" && File.ReadAllText(userConfig) == "user settings",
            "Updated the selected EXE in place and kept user settings");
    }

    private static ScriptPackageService.Package? SelectPackage(LaunchProject project, JsonDocument release, string? installedEntry) =>
        ScriptPackageService.ReadRelease(project, release.RootElement, installedEntry)?.Package;

    private static void CheckRollback(LaunchProject project, ScriptPackageService.Package package, string root)
    {
        var install = Path.Combine(root, "locked-update");
        var installed = Write(install, OneDragonInstallation.RuntimeLauncher, "previous version");
        var marker = Write(install, ScriptInstalledVersion.Marker, "zzz\nv2.6.2\n");
        var stage = Path.Combine(root, "rollback-stage");
        var unpacked = Path.Combine(stage, "unpacked");
        Write(unpacked, OneDragonInstallation.RuntimeLauncher, "candidate version");
        var logs = Path.Combine(root, "rollback-logs");
        const string correlation = "deadbeef1234";

        FailureLog.Configure(logs, logs);
        try
        {
            using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    ScriptPackageService.ApplyArchiveUpdate(project, package, unpacked, installed, stage, CancellationToken.None, correlation);
                    throw new InvalidOperationException("A locked version marker must prevent the update from completing.");
                }
                catch (IOException error) when (error is not ScriptPackageService.UpdateRollbackException) { }
            }

            Check(File.ReadAllText(installed) == "previous version", "Restored the executable replaced before the locked marker failed.");
            Check(File.ReadAllText(marker) == "zzz\nv2.6.2\n", "The previous version marker remains valid.");
            var journal = Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
            foreach (var name in new[] { "replace-installation", "rollback-completed" })
                Check(journal.Any(line => line.Contains($"[failure-v1] script-package.{name} ", StringComparison.Ordinal) &&
                    line.Contains($" {correlation} ", StringComparison.Ordinal)), $"Recorded {name} under the update ID.");
        }
        finally { FailureLog.Configure(null); }
    }

    private static JsonDocument Release(params string[] variants)
    {
        const string version = "v2.6.3";
        var assets = variants.Select(variant => $"ZenlessZoneZero-OneDragon-{version}-{variant}").Select(name => new
        {
            name,
            browser_download_url = $"https://github.com/OneDragon-Anything/ZenlessZoneZero-OneDragon/releases/download/{version}/{name}",
        });
        return JsonSerializer.SerializeToDocument(new { tag_name = version, assets });
    }

    private static string Write(string root, string relativePath, string content)
    {
        var path = Path.GetFullPath(Path.Combine(root, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }
}
