using System.Security.Cryptography;
using Yomori.Models;
using Package = Yomori.Services.ScriptPackageService.Package;

namespace Yomori.Services;

// New installs use only the managed root. An existing installation must be rechecked by the Host before replacement.
internal static class ScriptPackageInstall
{
    internal static string InstallerKey(LaunchProject project, Package package) =>
        ScriptSetup.Digest(new { project.Id, package.Version });

    internal static async Task<string> StageAsync(LaunchPresetLibrary library, LaunchProject project,
        string root, Package package, string? installed, string? hash,
        Func<string, Task<bool>> download, Func<Task<bool>> stillValid, CancellationToken token,
        string? correlation = null, bool inferPackageName = false, Func<string, bool>? recheckInstalled = null)
    {
        var folder = ScriptSetup.Folder(root, project);
        if (!ScriptSetup.LocalPath(folder) || (installed is null && Directory.Exists(folder))) return "stale";
        if (installed is not null && (!ScriptSetup.LocalPath(installed) || !File.Exists(installed) ||
            !(recheckInstalled?.Invoke(installed) ?? installed.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))) return "stale";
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
                if (recheckInstalled != null)
                {
                    // A nested entry in an archive must not widen the confirmed installation directory.
                    var archiveRoot = ScriptPackageService.UpdateArchiveRoot(extracted, token);
                    var allowed = installed.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        ? folder : Path.GetDirectoryName(installed)!;
                    var roots = Directory.EnumerateFiles(archiveRoot, "*", SearchOption.AllDirectories)
                        .Where(p => string.Equals(Path.GetFileName(p), Path.GetFileName(installed), StringComparison.OrdinalIgnoreCase))
                        .Select(p => Path.GetRelativePath(archiveRoot, p))
                        .Where(p => installed.EndsWith(Path.DirectorySeparatorChar + p, StringComparison.OrdinalIgnoreCase))
                        .Select(p => Path.TrimEndingDirectorySeparator(installed[..^p.Length])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (roots.Count != 1 || !(string.Equals(roots[0], allowed, StringComparison.OrdinalIgnoreCase) ||
                        roots[0].StartsWith(allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                        !recheckInstalled(installed)) return "stale";
                }
                ScriptPackageService.ApplyArchiveUpdate(project, package, extracted, installed, stage, token, correlation);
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
