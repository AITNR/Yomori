extern alias projection;
using System.Diagnostics;
using System.Text.Json;
using Receiver = projection::Yomori.ViewModels.Receiver;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Services;
using static Evidence;

internal static class Program
{
    private enum Ui { NeverOpened, Attached, Reconnect }

    private static async Task<int> Main()
    {
        Require(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
            "Requires a disposable Windows Actions runner");
        Console.WriteLine("A14 controlled Host + projection. No agent process, desktop, tray or OS delivery.");
        int passed = 0;
        foreach (bool split in new[] { false, true })
        foreach (var ui in Enum.GetValues<Ui>())
        for (int mask = 0; mask < 8; mask++)
        {
            bool remote = (mask & 1) != 0;
            var flags = new Switches(split ? !remote : remote, remote, (mask & 2) != 0, (mask & 4) != 0);
            Console.Write($"{ui} mask={mask} local={flags.Local} remote={flags.Remote}");
            try
            {
                await RunAsync(flags, ui);
                Console.WriteLine(" PASS");
                passed++;
            }
            catch (Exception error)
            {
                var frame = new StackTrace(error, true).GetFrames().FirstOrDefault(f => f.GetFileLineNumber() > 0);
                var reason = error.TargetSite?.DeclaringType?.Assembly == typeof(Program).Assembly ? error.Message : "";
                Console.WriteLine($" FAIL {error.GetType().Name} {Path.GetFileName(frame?.GetFileName())}:{frame?.GetFileLineNumber()} {reason}");
            }
        }
        Console.WriteLine($"A14 controlled cases {passed}/48. Device evidence pending.");
        return passed == 48 ? 0 : 1;
    }

    private static async Task RunAsync(Switches flags, Ui ui)
    {
        var id = Guid.NewGuid();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Require(Path.IsPathFullyQualified(local), "missing runner profile");
        var root = Path.Combine(local, "Yomori", "HostWorkspaces", id.ToString("N"));
        Require(!Directory.Exists(root), "workspace must be fresh");
        bool owned = false;
        Receiver? receiver = null;
        try
        {
            using var workspace = new Workspace(id);
            Require(workspace.Root == root, "workspace root");
            owned = true;
            using var host = new ControlledHost(workspace);
            var evidence = new Evidence(host.Inbox, flags);
            host.Configure(flags.Local, flags.Remote, flags.Channel, flags.Batch);
            Receiver Connect() => new(host.Epoch, host.Send);
            if (ui != Ui.NeverOpened) receiver = Connect();
            evidence.Check(receiver);
            var batches = new HashSet<string>();
            for (int round = 1; round <= 2; round++)
            {
                var (operation, plans) = host.Start();
                Require(batches.Add(plans[0].Batch), "reused batch");
                if (round == 2 && ui == Ui.Reconnect)
                {
                    receiver!.Dispose();
                    receiver = null; // Leave while the second batch is active, before any terminal events.
                }
                var reads = host.NoticeReads;
                if (round == 2) Array.Reverse(plans); // Exercise both local and remote as last to settle.
                foreach (var work in plans)
                {
                    if (work.Channel != "") CheckAgentDefaults(work);
                    host.Log.Record(work, 1, "started");
                    host.Log.Record(work, 1, "completed", child: new Child("sub", "child", "fixture", 0));
                    host.DrainTasks();
                    evidence.Check(receiver);
                    host.Log.Record(work, 1, "completed");
                    host.Log.Record(work, 1, "completed");
                    host.DrainTasks();
                    evidence.TaskDone(work, 1);
                    evidence.Check(receiver);

                    // The second task is still queued when FinishAsync receives the channel terminal.
                    host.Log.Record(work, 2, "completed");
                    host.Log.Record(work, 3, "completed"); // wait step, never a task notification
                    bool final = work == plans[^1];
                    await host.SettleAsync(operation, work, new Completion("completed", 0, null), final);
                    evidence.TaskDone(work, 2);
                    evidence.Settled(work, final);
                    evidence.Check(receiver);
                    host.Log.Record(work, 2, "completed"); // late result after settlement
                    host.DrainTasks();
                    evidence.Check(receiver);
                }
                if (receiver == null) Require(reads == host.NoticeReads, "unexpected frontend read");
                if (round == 1 && receiver != null) evidence.ReadOne(receiver);
                evidence.Check(receiver, workspace);
                evidence.Report(round, plans[0].Batch);
            }
            if (ui == Ui.NeverOpened) Require(host.NoticeReads == 0, "UI opened early");
            receiver ??= Connect();
            evidence.Check(receiver, workspace);
            if (ui == Ui.NeverOpened) evidence.ReadOne(receiver);
            evidence.Check(receiver, workspace);
        }
        finally
        {
            receiver?.Dispose();
            if (owned && Directory.Exists(root))
            {
                Workspace.CheckPath(root);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // The offline source test binds these serialized defaults to WorkspaceAgent's
    // frame initializer. No session or socket is opened by this check.
    private static void CheckAgentDefaults(Work work)
    {
        using var payload = JsonDocument.Parse(AgentProtocol.Serialize(new CommandFrame { Id = work.Command! }));
        var command = payload.RootElement;
        Require(command.GetProperty("notifyOnTaskDone").ValueKind == JsonValueKind.False &&
            command.GetProperty("notifyOnAllDone").ValueKind == JsonValueKind.False, "agent notification flags");
    }
}
