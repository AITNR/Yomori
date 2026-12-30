using Yomori.Services;
using Yomori.UseCases.Editing;

internal static class WorkspaceChecks
{
    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("yomori-workspace-");
        try
        {
            var moves = 0;
            var deletes = 0;
            var files = ScriptWorkspaceFiles.Local with
            {
                MoveFile = (from, to) =>
                {
                    if (++moves == 1) throw new IOException("fixture: locked target");
                    File.Move(from, to);
                },
                DeleteTree = path => { deletes++; Directory.Delete(path, recursive: true); }
            };
            var workspace = ScriptPackageWorkspace.Create(root.FullName, Guid.NewGuid().ToString("N"), files);
            var package = new ScriptPackageService.Package("1", "fixture.exe", "");
            var previous = Path.Combine(root.FullName, package.Name);
            File.WriteAllText(previous, "existing");
            var download = workspace.PrepareDownload(package);
            File.WriteAllText(download, "draft");
            try { workspace.PublishDownloadedInstaller(package, new CancellationToken(true)); }
            catch (OperationCanceledException) { }
            if (moves != 0 || !workspace.HasDownload) throw new InvalidOperationException("cancelled publication moved a file");
            try { workspace.PublishDownloadedInstaller(package, CancellationToken.None); }
            catch (IOException) { }
            if (moves != 1 || !workspace.HasDownload) throw new InvalidOperationException("failed move lost the download");
            var saved = workspace.PreserveFailedDownload();
            if (moves != 2 || workspace.HasDownload || File.ReadAllText(saved) != "draft" || File.ReadAllText(previous) != "existing")
                throw new InvalidOperationException("recovery overwrote the installed file");
            var stage = Path.GetDirectoryName(download)!;
            var marker = Directory.GetFiles(stage, ".yomori-owner-*").Single();
            var nonce = File.ReadAllBytes(marker);
            File.WriteAllText(marker, "changed");
            var rejected = false;
            try { await workspace.CleanupAsync(); }
            catch (IOException) { rejected = true; }
            if (!rejected || deletes != 0 || !Directory.Exists(stage)) throw new InvalidOperationException("unowned stage removed");
            File.WriteAllBytes(marker, nonce);
            workspace.KeepWorkspace = true;
            await workspace.CleanupAsync();
            if (deletes != 0) throw new InvalidOperationException("rollback workspace lost");
            workspace.KeepWorkspace = false;
            await workspace.CleanupAsync();
            if (deletes != 1 || Directory.Exists(stage) || !File.Exists(saved)) throw new InvalidOperationException("cleanup scope");
        }
        finally { root.Delete(recursive: true); }
    }
}
