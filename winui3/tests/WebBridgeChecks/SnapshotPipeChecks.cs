using System.Diagnostics;
using System.Text.Json;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

internal static class SnapshotPipeChecks
{
    private const int Size = Protocol.PageSize;
    private sealed record Page(int Offset, Guid Epoch, long Sequence, string Label,
        string Day = "2026-12-31", long Revision = 7);

    internal static async Task<int?> RunAsync(string[] args, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        if (args is ["--snapshot-pipe", var workspace, var parent])
        {
            try
            {
                await ServeAsync(Guid.Parse(workspace), int.Parse(parent), ct);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL snapshot pipe server: {ex.GetType().Name} {ex.TargetSite?.Name}");
                return 1;
            }
        }

        // Stage only the test apphost and its managed dependencies. HostClient verifies
        // the real server process image, user, session and integrity on every connection.
        var id = Guid.NewGuid();
        var root = Directory.CreateTempSubdirectory("Yomori-SnapshotPipe-");
        try
        {
            var image = Path.Combine(root.FullName, "Yomori.Host.exe");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "WebBridgeChecks.exe"), image);
            foreach (var pattern in new[] { "*.dll", "WebBridgeChecks.*.json" })
                foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, pattern))
                    File.Copy(file, Path.Combine(root.FullName, Path.GetFileName(file)));
            using var server = Process.Start(new ProcessStartInfo(image)
            {
                WorkingDirectory = root.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { "--snapshot-pipe", id.ToString(), Environment.ProcessId.ToString() }
            })!;
            try
            {
                await CheckPagesAsync(server, id, root.FullName, check, ct);
                server.StandardInput.Close();
                await server.WaitForExitAsync(ct);
                check(server.ExitCode == 0, "snapshot pipe server failed");
            }
            finally
            {
                if (!server.HasExited) { server.Kill(); await server.WaitForExitAsync(); }
            }
        }
        catch (Exception ex)
        {
            check(false, $"snapshot pipe replay failed: {ex.GetType().Name} {ex.TargetSite?.Name}");
        }
        finally { root.Delete(recursive: true); }
        return null;
    }

    private static async Task CheckPagesAsync(Process server, Guid workspace, string directory,
        Action<bool, string> check, CancellationToken ct)
    {
        // Standard I/O carries the test schedule only. All Hello, Request and Reply
        // frames use fresh connections to the production workspace pipe name.
        async Task<T> Replay<T>(Page[] pages, Func<Task<T>> read)
        {
            await server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(pages));
            if (await server.StandardOutput.ReadLineAsync(ct) != "ready") throw new IOException("snapshot server not ready");
            var result = await read();
            if (await server.StandardOutput.ReadLineAsync(ct) != "done") throw new IOException("incomplete snapshot replay");
            return result;
        }

        var epoch = Guid.NewGuid();
        var first = new Page(0, epoch, 10, "base");
        var last = first with { Offset = Size, Sequence = 11 };
        var client = new HostClient(workspace, directory, "web-readonly", WebReadCapabilities.Required);
        var raw = await Replay([first, last], () => client.ReadSnapshotAsync(ct));
        check(raw.Position == new Cursor(epoch, 10) && raw.Tasks.Length == Size + 2 && raw.Today.Length == Size + 1,
            "paged snapshot lost the first cursor or used the same length for both lists");
        check(raw.Tasks[^1].Name == $"base-task-{Size + 1}" && raw.Today[0].Tasks.SequenceEqual(raw.Tasks.Skip(Size).Select(t => t.Id)) &&
            raw.Today[^1].Tasks.SequenceEqual(raw.Tasks.Take(2).Select(t => t.Id)), "raw snapshot lost cross-page references");

        using var bridge = new HostReadBridge(workspace, directory);
        var a = new DeviceGrant(Guid.NewGuid(), "A", workspace, ["a"], DateTimeOffset.UtcNow.AddHours(1), default);
        var b = a with { DeviceId = Guid.NewGuid(), DeviceName = "B", Channels = ["b"] };
        async Task<BridgeResponse> Read(Page[] pages, DeviceGrant grant, Guid expected)
        {
            var request = new BridgeRequest(Guid.NewGuid(), "snapshot", Epoch: expected);
            var result = await Replay(pages, () => bridge.ReadAsync(request, grant, ct));
            check(result.Id == request.Id && !result.More, "Bridge returned a mismatched or partial snapshot reply");
            return result;
        }

        foreach (var grant in new[] { a, b })
        {
            var reply = await Read([first, last], grant, epoch);
            var view = reply.Snapshot;
            int parity = grant == a ? 0 : 1;
            string channel = grant.Channels.Single();
            var ids = Enumerable.Range(0, Size + 2).Where(i => i % 2 == parity).Select(i => $"base-task-{i}").ToArray();
            check(reply.Status == "ok" && view?.Position == new WebCursor(epoch, 10) &&
                view.Channels is [var only] && only.Id == channel && view.Tasks.Select(t => t.Id).SequenceEqual(ids) &&
                view.Tasks.Select(t => t.Name).SequenceEqual(ids),
                $"device {channel} lost its second-page task or saw another device's library");
            check(view != null && view.Today.Length == Size / 2 + 1 + parity &&
                view.Today.All(s => s.Channels.SequenceEqual([channel]) && s.Queues is [var q] && q.Channel == channel &&
                    q.Tasks.SequenceEqual(s.Tasks) && s.Tasks is [var task] && ids.Contains(task)) &&
                view.Today[0].Tasks.Single() == ids[^1] && view.Today[^1].Tasks.Single() == ids[0],
                $"device {channel} lost cross-page queue ownership");
        }

        // Change only one consistency key at a time. Distinct payloads catch either
        // page surviving from the rejected attempt, even if the metadata looks fresh.
        foreach (var changed in new[] { last with { Day = "2027-01-01" }, last with { Revision = 8 } })
        {
            var retry = changed with { Offset = 0, Sequence = 12, Label = "fresh" };
            var tail = retry with { Offset = Size, Sequence = 13 };
            var reply = await Read([first, changed, retry, tail], a, epoch);
            var view = reply.Snapshot;
            check(reply.Status == "ok" && view?.Position == new WebCursor(epoch, 12) &&
                view.TodayKey == retry.Day && view.Revision == retry.Revision &&
                view.Tasks.Length == Size / 2 + 1 && view.Tasks.All(t => t.Id.StartsWith("fresh-", StringComparison.Ordinal)) &&
                view.Today.Length == Size / 2 + 1 && view.Today.All(s => s.Id.StartsWith("fresh-", StringComparison.Ordinal)),
                changed.Day != first.Day ? "mixed dates after midnight" : "mixed revisions after a calendar edit");
        }
        var unstable = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? first : last) with
            { Revision = 7 + i, Sequence = 10 + i }).ToArray();
        check(await Read(unstable, a, epoch) is { Status: "error", Snapshot: null }, "Bridge returned a snapshot after three failed reads");
        check(await Read([first, last with { Epoch = Guid.NewGuid() }], a, epoch) is { Status: "error", Snapshot: null },
            "Bridge merged a page after Host restart");
        check(await Read([first, last], a, Guid.NewGuid()) is { Status: "resync", Snapshot: null },
            "Bridge returned a snapshot for a stale caller epoch");
    }

    private static async Task ServeAsync(Guid workspace, int parentPid, CancellationToken ct)
    {
        using var parent = Process.GetProcessById(parentPid);
        var clientImage = parent.MainModule!.FileName;
        var name = LocalPipe.Name(workspace, AppContext.BaseDirectory);
        while (await Console.In.ReadLineAsync(ct) is { } line)
        {
            var pages = JsonSerializer.Deserialize<Page[]>(line)!;
            for (int i = 0; i < pages.Length; i++)
            {
                var page = pages[i];
                using var pipe = LocalPipe.Listen(name);
                if (i == 0) Console.WriteLine("ready");
                await pipe.WaitForConnectionAsync(ct);
                if (LocalPipe.Verify(pipe, clientImage) != parentPid || parent.HasExited) throw new UnauthorizedAccessException();
                var hello = await LocalPipe.ReadAsync<Hello>(pipe, ct);
                if (hello.Workspace != workspace || hello.Role != "web-readonly" || hello.Build != LocalPipe.Build ||
                    hello.Major != Protocol.Major || hello.Minor != Protocol.Minor || !hello.Required.SequenceEqual(WebReadCapabilities.Required))
                    throw new InvalidDataException("snapshot hello");
                await LocalPipe.WriteAsync(pipe, new Welcome(workspace, Protocol.Major, Protocol.Minor, page.Epoch,
                    Environment.ProcessId, Protocol.Capabilities, null, LocalPipe.Build, hello.Role), ct);
                var request = await LocalPipe.ReadAsync<Request>(pipe, ct);
                if (request.Id == Guid.Empty || request.Command != new Command("snapshot", Offset: page.Offset) || request.Epoch != pages[0].Epoch)
                    throw new InvalidDataException("snapshot request");
                var position = new Cursor(page.Epoch, page.Sequence);
                // HostState rejects a request pinned to the previous Host, even if the
                // new Host happens to have the same day, scope and calendar revision.
                var reply = request.Epoch != page.Epoch
                    ? new Reply(request.Id, position, Error: new("resync", "identity", "restart", "reload"))
                    : new Reply(request.Id, position, Snapshot: MakePage(page, position), More: page.Offset == 0);
                await LocalPipe.WriteAsync(pipe, reply, ct);
            }
            Console.WriteLine("done");
        }
    }

    private static Snapshot MakePage(Page page, Cursor position)
    {
        string Id(int i) => $"{page.Label}-task-{i}";
        SlotInfo Slot(int i)
        {
            // Both boundary slots mix two queues and reference the opposite task page.
            int start = i == 0 ? Size : 0;
            QueueInfo[] queues = (i is 0 or Size)
                ? [new("a", true, [Id(start)]), new("b", true, [Id(start + 1)])]
                : [new(i % 2 == 0 ? "a" : "b", true, [Id(i)])];
            return new($"{page.Label}-slot-{i}", null, queues.SelectMany(q => q.Tasks).ToArray(), queues.Select(q => q.Channel).ToArray(), queues);
        }
        var tasks = Enumerable.Range(0, Size + 2).Skip(page.Offset).Take(Size).Select(i => new TaskInfo(Id(i), Id(i), true, 1, null));
        var slots = Enumerable.Range(0, Size + 1).Skip(page.Offset).Take(Size).Select(Slot);
        return new(position, page.Revision, false, new(1, false), tasks.ToArray(), slots.ToArray(), null, null, 0, false, null,
            TodayKey: page.Day, TodayScope: "default", Profile: new("v1", "system", false, false, false,
                [new("a", "A", true, ""), new("b", "B", true, "")]));
    }
}
