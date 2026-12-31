using System.IO.Compression;
using System.Security.Cryptography;
using Yomori.Models;
using Yomori.Services;

// No external download or launch. The fixture apphost is only read as a known PE file.
if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_TEMP") is not { } temp) return 2;
var root = Directory.CreateTempSubdirectory("yomori-recovery-").FullName;
var project = new LaunchProject { Id = "fixture", Entries = ["Worker.exe"] };
var library = new LaunchPresetLibrary { Projects = [project] };
var package = new ScriptPackageService.Package("2.0", "fixture.zip", "https://example.invalid/fixture.zip");
var folder = Directory.CreateDirectory(ScriptSetup.Folder(root, project)).FullName;
var installed = Path.Combine(folder, "Worker.exe");
var marker = Path.Combine(folder, ScriptInstalledVersion.Marker);
var user = Path.Combine(folder, "settings.json");
File.WriteAllText(installed, "old entry");
File.WriteAllText(marker, "original marker");
File.WriteAllText(user, "user settings");
var fixture = Path.Combine(root, "fixture.zip");
using (var archive = ZipFile.Open(fixture, ZipArchiveMode.Create))
{
    archive.CreateEntryFromFile(Path.Combine(temp, "worker", "HostWorker.exe"), "Worker.exe");
    using var output = new StreamWriter(archive.CreateEntry("added/file.txt").Open());
    output.Write("new file");
}
var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture)));
void Check(bool ok, string stage)
{
    if (!ok) throw new InvalidOperationException(stage);
}
async Task<string> Stage(string mode)
{
    using var cancel = new CancellationTokenSource();
    return await ScriptPackageInstall.StageAsync(library, project, root, package, installed,
        mode == "mismatch" ? new string('0', 64) : digest, file =>
        {
            if (mode == "interrupted") { File.WriteAllText(file, "partial"); return Task.FromResult(false); }
            File.Copy(fixture, file);
            return Task.FromResult(true);
        }, () =>
        {
            if (mode == "cancel") cancel.Cancel();
            return Task.FromResult(mode != "stale");
        }, cancel.Token);
}
void VerifyOriginal(string stage)
{
    Check(File.ReadAllText(installed) == "old entry" && File.ReadAllText(marker) == "original marker" &&
        File.ReadAllText(user) == "user settings" && !Directory.Exists(Path.Combine(folder, "added")) &&
        !Directory.EnumerateDirectories(root, ".staging-*").Any(), stage);
    Console.WriteLine("PASS package recovery " + stage);
}
foreach (var (mode, expected) in new[] { ("interrupted", "download_failed"), ("mismatch", "hash_mismatch"), ("stale", "stale") })
{
    Check(await Stage(mode) == expected, mode);
    VerifyOriginal(mode);
}
try { await Stage("cancel"); throw new InvalidOperationException("cancel ignored"); }
catch (OperationCanceledException) { VerifyOriginal("cancel before publish"); }
// Version marker is replaced last, after the new directory, file and entry have been published.
using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    try { await Stage("locked"); throw new InvalidOperationException("locked marker ignored"); }
    catch (IOException error) when ((error.HResult & 65535) == 32) { }
}
VerifyOriginal("locked final marker");
Check(await Stage("retry") == "updated" && ScriptPackageService.IsWindowsExecutable(installed) &&
    File.ReadAllLines(marker).SequenceEqual(new[] { project.Id, package.Version }) &&
    File.ReadAllText(user) == "user settings" && File.ReadAllText(Path.Combine(folder, "added", "file.txt")) == "new file" &&
    !Directory.EnumerateDirectories(root, ".staging-*").Any(), "retry");
Console.WriteLine("PASS package recovery retry");
return 0;
