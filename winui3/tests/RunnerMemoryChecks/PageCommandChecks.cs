using Yomori.Models;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Scheduling;

internal static class PageCommandChecks
{
    public static Task Run()
    {
        CheckImport();
        CheckCredentials();
        return Task.CompletedTask;
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void CheckImport()
    {
        var events = new List<string>();
        var document = new CalendarDocument { Revision = 4 };
        var legacy = new DailyPlanDocument();
        var ready = true;
        var backupFails = false;
        var conflict = false;
        var clockFails = false;
        var commands = new CalendarImportCommands(() => document.Copy(), () => legacy,
            () => Array.Empty<TaskConfig>(), () => [], () => new DateOnly(2026, 12, 29), () => ready,
            () => { events.Add("backup"); if (backupFails) throw new IOException(); },
            (draft, revision) =>
            {
                events.Add("save");
                Require(revision == document.Revision && draft.Days.ContainsKey("2026-12-29"), "Preview revision and imported rest day");
                return !conflict;
            },
            () => { events.Add("clock"); return !clockFails; });
        bool Reload() { events.Add("page"); return true; }
        Require(!commands.HasLegacyImportData(), "Empty legacy source");
        legacy.Days.Add("2026-12-29", new DailySchedule());
        Require(commands.HasLegacyImportData(), "Legacy rest days count as data");
        CalendarImportRequest Begin() => commands.Preview(ImportPolicy.EmptyOnly, false, document.Revision);
        var cancelled = Begin();
        Require(cancelled.Confirm(false, () => true, Reload) == ImportResult.Cancelled &&
            cancelled.Confirm(true, () => true, Reload) == ImportResult.Stale, "Cancellation consumes the request");
        var old = Begin();
        document.Revision++;
        Require(old.Confirm(true, () => true, Reload) == ImportResult.Stale, "Revision changed during confirmation");
        Require(Begin().Confirm(true, () => false, Reload) == ImportResult.Stale, "Dirty or detached editor");
        var busy = Begin();
        ready = false;
        Require(busy.Confirm(true, () => true, Reload) == ImportResult.Stale, "Execution began during confirmation");
        ready = true;
        var strict = Begin();
        document.Week[0] = [];
        Require(!commands.CanOffer(document) && strict.Confirm(true, () => true, Reload) == ImportResult.Stale && events.Count == 0,
            "An explicit rest day is an existing rule, even with unchanged revision");
        document.Week.Clear();
        backupFails = true;
        try { Begin().Confirm(true, () => true, Reload); throw new InvalidOperationException("Backup failure was ignored"); }
        catch (IOException) { Require(events.SequenceEqual(new[] { "backup" }), "No write after failed backup"); }
        backupFails = false;
        events.Clear();
        conflict = true;
        Require(Begin().Confirm(true, () => true, Reload) == ImportResult.Stale &&
            events.SequenceEqual(new[] { "backup", "save" }), "Lock-time conflict leaves the backup without refreshing");
        conflict = false;
        events.Clear();
        clockFails = true;
        var once = Begin();
        Require(once.Confirm(true, () => true, Reload) == ImportResult.RefreshFailed &&
            once.Confirm(true, () => true, Reload) == ImportResult.Stale &&
            events.SequenceEqual(new[] { "backup", "save", "clock", "page" }), "Clock failure cannot replay the write");
        clockFails = false;
        events.Clear();
        Require(Begin().Confirm(true, () => true, () => throw new IOException()) == ImportResult.RefreshFailed &&
            events.SequenceEqual(new[] { "backup", "save", "clock" }), "Page failure is post-commit");
        document.Days.Add("2026-12-29", []);
        events.Clear();
        Require(commands.Preview(ImportPolicy.Merge, true).Confirm(true, () => true, Reload) == ImportResult.Saved &&
            events.SequenceEqual(new[] { "backup", "save", "clock", "page" }), "Task settings allow previewed merge");
    }

    private static void CheckCredentials()
    {
        int reads = 0, writes = 0, clears = 0;
        var configured = false;
        var commands = new MirrorCredentialCommands(() => { reads++; return configured; },
            _ => { writes++; configured = true; return true; }, () => { clears++; configured = false; return true; });
        Require(commands.Configured() == false && commands.Save(" ") == CredentialResult.Empty && writes == 0, "Empty input is not saved");
        var input = Guid.NewGuid().ToString("N");
        Require(commands.Save(input) == CredentialResult.Saved && commands.Configured() == true &&
            commands.Clear() == CredentialResult.Cleared && commands.Configured() == false &&
            reads == 3 && writes == 1 && clears == 1, "Only presence and operation results reach the page");
        var rejected = new MirrorCredentialCommands(() => false, _ => false, () => false);
        Require(rejected.Save(input) == CredentialResult.Failed && rejected.Clear() == CredentialResult.Failed, "Rejected changes");
        var unavailable = new MirrorCredentialCommands(() => throw new IOException(input),
            _ => throw new IOException(input), () => throw new IOException(input));
        Require(unavailable.Configured() is null && unavailable.Save(input) == CredentialResult.Failed &&
            unavailable.Clear() == CredentialResult.Failed, "Credential exceptions must not escape or return secret text");
    }
}
