using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Services;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

internal sealed partial class MigrationStore
{
    private static IEnumerable<string> LegacyArchive(string root)
    {
        foreach (var file in Inputs(root, false)) yield return file;
        foreach (var file in Files(Path.Combine(root, "logs"))) yield return file;
        // A data-only export need not contain an executable. Do not archive unrelated files
        // from a folder selected by the user. A real package includes its matched components.
        if (!Exists(Path.Combine(root, "Yomori.exe"))) yield break;
        foreach (var file in Directory.EnumerateFiles(root))
            if (Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe" or ".pri" or ".winmd" or ".xbf" or ".json" or ".config" or ".xml") yield return file;
        foreach (var sub in new[] { "assets", "server", "client", "agent", "webbridge", "runtimes", "Views", "Resources", "tools" })
            foreach (var file in Files(Path.Combine(root, sub))) yield return file;
    }

    private static void CopyChecked(string source, string destination)
    {
        using var input = Open(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }

    private static void CopyTree(string source, string target, IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(source, file);
            if (!Path.IsPathFullyQualified(file) || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative))
                throw new UnauthorizedAccessException();
            string output = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            CopyChecked(file, output);
        }
    }

    private static void CopyRecovery(string source, string target, string branch, string journal)
    {
        string folder = Path.Combine(source, "backups", branch);
        string marker = Path.Combine(folder, journal);
        if (!Exists(marker)) return;
        var record = LegacyQueueSource.Capture(marker).ParseObject();
        if (record["Stage"]?.ToString() == "complete") return;
        string name = record["Folder"]?.ToString() ?? throw new InvalidDataException();
        if (name.Length != 24 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new InvalidDataException();
        var recovery = Path.Combine(folder, name);
        var needed = Files(recovery).Where(p => Path.GetFileName(p) is "config.v1.json" or "config.after.json" or
            "calendar.after.json" or "daily_orchestration.v1.json" or Calendar or "explicit-row-mappings.json").ToArray();
        foreach (var file in needed.Where(f => Path.GetFileName(f).StartsWith("config.", StringComparison.Ordinal)))
            RejectSecrets(LegacyQueueSource.Capture(file).ParseObject());
        CopyTree(source, target, needed.Append(marker));
    }

    private void Prepare(Transfer job, string candidate)
    {
        Ensure(candidate);
        string config = Path.Combine(candidate, Config), calendar = Path.Combine(candidate, Calendar);
        if (job.New)
        {
            // Only an explicit fresh start with a second, empty inventory reaches here.
            _ = new ConfigManager(config).LoadForWorkspace();
            return;
        }
        var origin = job.Source!;
        if (job.Replace) CopyTree(origin.Path, candidate, Files(origin.Path));
        else
        {
            CopyChecked(Path.Combine(origin.Path, Config), config);
            HostMigrationHistory.Capture(origin.Path, candidate, job.History, job.Day);
            foreach (var name in new[] { Wizard, Calendar })
                if (Exists(Path.Combine(origin.Path, name))) CopyChecked(Path.Combine(origin.Path, name), Path.Combine(candidate, name));
            if (origin.NeedsUpgrade)
            {
                CopyRecovery(origin.Path, candidate, "channel-removal", "pending.json");
                CopyRecovery(origin.Path, candidate, "calendar-import", "queue-retirement.json");
                if (Exists(Path.Combine(origin.Path, Legacy))) CopyChecked(Path.Combine(origin.Path, Legacy), Path.Combine(candidate, Legacy));
            }
        }
        ChannelRemovalFiles.Recover(config);
        var before = new CalendarStore(calendar).Read();
        if (origin.View.NeedsMapping != (job.Queue != null) ||
            job.Queue != null && job.Queue.Plan.Source != origin.View.Choice) throw Changed();
        // Replay only the sealed selection, against the already copied originals. No client
        // arguments enter this path during recovery, even if the first reply was lost.
        var projection = job.Queue == null ? null : ProjectQueue(ReadQueue(candidate, job.Day), job.Queue.Plan, job.Day);
        if (projection?.Digest != job.Queue?.ResultDigest) throw Changed();
        var result = projection == null ? LegacyQueueRetirement.Upgrade(config, job.Day)
            : LegacyQueueRetirement.Upgrade(config, job.Day, choices: projection.Decisions, startupMapping: true);
        if (!result.Complete) throw new MigrationConflict("旧任务与日历无法无损转换，已保留原件。请撤回并核对备份。");
        _checkpoint?.Invoke("converted");
        var after = new CalendarStore(calendar).Read();
        if (projection != null && Fingerprint(after) != projection.Digest) throw Changed();
        if (before.Runs.Any(r => !after.Runs.Any(saved => Fingerprint(saved) == Fingerprint(r))) ||
            before.Library.Any(t => !after.Library.Any(saved => saved.Id == t.Id && Fingerprint(saved) == Fingerprint(t))) ||
            before.Bindings.Any(b => !after.Bindings.Any(saved => Fingerprint(b) == Fingerprint(saved))) ||
            after.Revision < before.Revision) throw Changed();
        if (after.CalendarMode)
        {
            // Only the mode and its document revision change. Never serialize a projected model
            // over a live calendar: older clients do not know every extension field.
            var data = LegacyQueueSource.Capture(calendar).ParseObject();
            data["CalendarMode"] = false;
            data["Revision"] = checked(after.Revision + 1);
            Write(calendar, JsonSerializer.SerializeToUtf8Bytes(data));
            after.CalendarMode = false;
            after.Revision++;
        }
        var back = new CalendarStore(calendar).Read();
        if (Fingerprint(after) != Fingerprint(back)) throw Changed();
        for (int offset = 0; offset < 15; offset++)
        {
            var day = job.Day.AddDays(offset);
            if (Fingerprint(after.Resolve(day)) != Fingerprint(back.Resolve(day))) throw Changed();
        }
        string hold = Path.Combine(candidate, Hold);
        if (!Exists(hold)) Write(hold, JsonSerializer.SerializeToUtf8Bytes(job.Transaction), false);
        var check = Inspect(candidate, job.Target, "", job.Day);
        if (check.NeedsUpgrade || check.View.Pending != 0) throw new MigrationConflict("副本仍有未决操作。已停止切换，请核对原件。");
        _checkpoint?.Invoke("verified");
    }
}
