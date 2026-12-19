using System.Security.Cryptography;
using Yomori.Models;
using Package = Yomori.Services.ScriptPackageService.Package;

namespace Yomori.Services;

// The input archive and the destination are local to this worker, never caller-supplied paths.
internal static class ScriptPackageInstall
{
    internal sealed record VerifiedReplacement(string Project, string Version, string Path, string Before, string After);

    internal static string InstallerKey(LaunchProject project, Package package) =>
        ScriptSetup.Digest(new { project.Id, package.Version });

    internal static async Task<string> StageAsync(LaunchPresetLibrary library, LaunchProject project,
        string root, Package package, string? installed, string? hash,
        Func<string, Task<bool>> download, Func<Task<bool>> stillValid, CancellationToken token,
        string? correlation = null, bool inferPackageName = false, Action<VerifiedReplacement>? verified = null)
    {
        var folder = ScriptSetup.Folder(root, project);
        if (!ScriptSetup.LocalPath(folder) || (installed is null && Directory.Exists(folder))) return "stale";
        if (installed is not null && (!ScriptSetup.LocalPath(installed) || !File.Exists(installed) ||
            !installed.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return "stale";
        var stage = Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"));
        var keep = false;
        Directory.CreateDirectory(stage);
        try
        {
            var archive = Path.Combine(stage, "package" + (inferPackageName ? ".download" :
                package.IsArchive ? Path.GetExtension(package.Name) : ".exe"));
            if (!await download(archive)) { token.ThrowIfCancellationRequested(); return "download_failed"; }
            token.ThrowIfCancellationRequested();
            if (hash is not null)
            {
                await using var input = File.OpenRead(archive);
                var actual = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
                if (!Convert.ToHexString(actual).Equals(hash, StringComparison.OrdinalIgnoreCase)) return "hash_mismatch";
            }
            if (inferPackageName)
            {
                var name = ScriptPackageService.MirrorPackageName(project, package.Version, archive);
                if (name is null) return "unsupported_package";
                package = package with { Name = name };
                var renamed = Path.Combine(stage, "package" + Path.GetExtension(name));
                File.Move(archive, renamed);
                archive = renamed;
            }
            var extracted = Path.Combine(stage, "extracted");
            IReadOnlyList<string> entries = package.IsArchive
                ? await ScriptPackageService.ExtractAsync(project, package, archive, extracted, token,
                    writeVersionMarker: installed is null, library: library, correlation: correlation)
                : Array.Empty<string>();
            token.ThrowIfCancellationRequested();
            if (!await stillValid() || !ScriptSetup.LocalPath(folder)) return "stale";
            token.ThrowIfCancellationRequested();
            if (!package.IsArchive && !package.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "unsupported_package";
            var installer = !package.IsArchive ? archive : entries.Count == 0
                ? ScriptPackageService.FindSingleInstaller(project, extracted) : null;
            if (installer is not null)
            {
                if (!ScriptPackageService.IsWindowsExecutable(installer)) return "invalid_package";
                var inbox = Path.Combine(root, "Installers");
                if (!ScriptSetup.LocalPath(inbox)) return "invalid_directory";
                Directory.CreateDirectory(inbox);
                var target = Path.Combine(inbox, InstallerKey(project, package) + ".exe");
                if (!File.Exists(target)) File.Move(installer, target);
                return "manual_required";
            }
            if (entries.Count == 0) return "no_entry";
            if (installed is not null)
            {
                if (!entries.Any(p => Path.GetFileName(p).Equals(Path.GetFileName(installed), StringComparison.OrdinalIgnoreCase)
                    && ScriptPackageService.IsWindowsExecutable(p))) return "incompatible_package";
                // Bind inheritance to the checked archive, not to a version marker in a writable folder.
                VerifiedReplacement? proof = null;
                if (hash != null && verified != null && ManagedScriptSettings.Adapters.Any(a => a.Script == project.Id))
                {
                    var rootForUpdate = ScriptPackageService.UpdateArchiveRoot(extracted, token);
                    var matching = entries.Where(p => installed.EndsWith(Path.DirectorySeparatorChar +
                        Path.GetRelativePath(rootForUpdate, p), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (matching.Length == 1 && ManagedScriptSettings.EntryDigest(installed, token) is { } before
                        && ManagedScriptSettings.EntryDigest(matching[0], token) is { } after)
                        proof = new(project.Id, package.Version.TrimStart('v', 'V'), installed, before, after);
                }
                ScriptPackageService.ApplyArchiveUpdate(project, package, extracted, installed, stage, token, correlation);
                if (proof != null && ManagedScriptSettings.EntryDigest(installed) == proof.After) verified!(proof);
                return "updated";
            }
            var runnable = entries.Any(p => ScriptSetup.EntryType(p) == "executable" && ScriptPackageService.IsWindowsExecutable(p)
                && !(project.Id == OneDragonInstallation.ProjectId && Path.GetFileName(p).Equals(
                    OneDragonInstallation.SourceLauncher, StringComparison.OrdinalIgnoreCase)));
            if (!runnable)
            {
                var inbox = Path.Combine(root, "Installers");
                if (!ScriptSetup.LocalPath(inbox)) return "invalid_directory";
                Directory.CreateDirectory(inbox);
                var target = Path.Combine(inbox, InstallerKey(project, package));
                if (!Directory.Exists(target)) Directory.Move(extracted, target);
                return "manual_required";
            }
            Directory.Move(extracted, folder);
            return "installed";
        }
        catch (ScriptPackageService.UpdateRollbackException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.script-package-install.stage-async.6d7b9f09", handledRoute: true);
            keep = true; throw;
        }
        finally
        {
            if (!keep && Directory.Exists(stage))
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("script-package.cleanup-staging", error, correlation, level: FailureLog.Level.Warning);
                }
            }
        }
    }
}
