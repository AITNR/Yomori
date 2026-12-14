using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Yomori.Models;
using Yomori.Services;

if (args.Length == 2 && args[0] == "--exit-probe")
{
    var center = new NotificationCenter(args[1], TimeSpan.FromMinutes(1));
    center.Add("exit-probe", "pending at process exit", AppNotificationKinds.Info);
    return 0;
}

var tests = new (string Name, Action Run)[]
{
    ("rapid mutations coalesce into one background write", TestRapidMutationsCoalesce),
    ("explicit flush, 50-item bound, clear and reset semantics", TestExplicitFlushAndLifecycle),
    ("full release notes survive refresh and persistence", TestUpdateDetails),
    ("release notes parse tables, formatting and links", TestReleaseNotesMarkdown),
    ("download progress starts indeterminate, shows a percentage, and clears", TestDownloadProgress),
    ("corrupt file remains tolerant and next flush repairs it", TestCorruptFileTolerance),
    ("history write failures coalesce and recovery preserves current notifications", TestHistoryWriteFailure),
    ("binding and notification observer faults preserve mutations and are correlated", TestNotificationObserverFaults),
    ("process exit flushes a still-pending snapshot", TestProcessExitFlush),
};

var failures = new List<string>();
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures.Add($"{test.Name}: {ex.Message}");
        Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}

Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} notification checks passed");
foreach (var failure in failures)
{
    Console.WriteLine(failure);
}

return failures.Count == 0 ? 0 : 1;

static void TestReleaseNotesMarkdown()
{
    const string notes = """
        ## 本次编译的归档

        这是第 **230** 次构建，*测试版*，~~旧说明~~。

        | 项 | 值 |
        |---|---|
        | 版本 | `2.6.2-dev.230` |
        | 构建 | [run #230](https://github.com/AITNR/Yomori/actions/runs/48926682766) |

        ### 本次提交

        ```
        fix(scripts): import WinUI automation peers namespace
        ```

        - 外层列表
          - 内层列表

        3. 安装前先关闭程序

        > 请阅读说明

        ---

        <b>这里按文字显示</b>

        ![截图](https://example.com/image.png)
        """;

    var document = ReleaseNotesMarkdown.Parse(notes);
    Equal(2, document.Descendants<HeadingBlock>().Count(), "headings stay in document order");
    var table = document.Descendants<Table>().Single();
    Equal(2, ReleaseNotesMarkdown.GetTableColumnCount(table), "a trailing pipe adds no extra display column");
    Equal(3, table.Count, "header and both table rows are preserved");
    Assert(((TableRow)table[0]).IsHeader, "the first row is the table header");
    Equal("2.6.2-dev.230", document.Descendants<CodeInline>().Single().Content, "inline code excludes backticks");
    Equal(3, document.Descendants<EmphasisInline>().Count(), "bold, italic and strikethrough are parsed");
    Assert(document.Descendants<FencedCodeBlock>().Single().Lines.ToString().StartsWith("fix(scripts):"),
        "fenced code keeps the commit message without delimiters");
    Equal(3, document.Descendants<ListBlock>().Count(), "both nested and numbered lists are retained");
    Assert(document.Descendants<QuoteBlock>().Any() && document.Descendants<ThematicBreakBlock>().Any(),
        "quotes and thematic breaks stay distinct");
    Assert(!document.Descendants<HtmlBlock>().Any() && !document.Descendants<HtmlInline>().Any(),
        "remote HTML remains literal text");
    var links = document.Descendants<LinkInline>().ToList();
    Assert(links.Any(link => link.IsImage), "image alt text can be read from the syntax tree");
    Equal("github.com", ReleaseNotesMarkdown.GetWebLink(links.Single(link => !link.IsImage).Url)!.Host,
        "release link keeps its validated web address");

    foreach (var invalid in new[] { "file:///C:/Windows", "javascript:alert(1)", "mailto:person@example.com", "relative.md", "https://" })
    {
        Assert(ReleaseNotesMarkdown.GetWebLink(invalid) is null, $"reject non-web or invalid address {invalid}");
    }

    Assert(!ReleaseNotesMarkdown.Parse("| 项 | 值 |\n没有表格分隔线").Descendants<Table>().Any(),
        "a malformed table remains readable as text");
}

static void TestRapidMutationsCoalesce()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "notifications.json");
    var center = new NotificationCenter(path, TimeSpan.FromSeconds(1));

    for (var i = 0; i < 20; i++)
    {
        center.Add($"n{i}", $"body {i}", AppNotificationKinds.Info);
    }

    center.MarkRead(center.Items[0]);
    center.MarkRead(center.Items[4]);
    center.Remove(center.Items[10]);
    center.Add("latest", "last body", AppNotificationKinds.Download);

    Equal(20, center.Items.Count, "in-memory collection updates immediately");
    Equal(18, center.UnreadCount, "unread count updates immediately");
    Assert(!File.Exists(path), "rapid mutations do not synchronously create the JSON file");

    WaitUntil(
        () => center.PersistenceWriteCount == 1
              && TryLoad(path, out var rows)
              && rows.Count == 20
              && rows[0].Title == "latest",
        TimeSpan.FromSeconds(6),
        "latest snapshot is eventually written");

    Equal(1, center.PersistenceWriteCount, "all rapid mutations share one bounded background write");

    var loaded = new NotificationCenter(path, TimeSpan.FromMinutes(1));
    loaded.Load();
    Equal(20, loaded.Items.Count, "reopened collection has the merged final size");
    Equal(18, loaded.UnreadCount, "reopened collection preserves merged read state");
    Equal("latest", loaded.Items[0].Title, "newest notification remains first");
    Assert(loaded.Items.All(item => item.Title != "n9"), "removed notification stays removed in the merged snapshot");

    center.ResetOnStartup();
    loaded.ResetOnStartup();
}

static void TestExplicitFlushAndLifecycle()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "notifications.json");
    var center = new NotificationCenter(path, TimeSpan.FromMinutes(1));

    for (var i = 0; i < 60; i++)
    {
        center.Add($"n{i}", $"body {i}", AppNotificationKinds.Info);
    }

    Equal(NotificationCenter.MaxItems, center.Items.Count, "in-memory collection enforces the 50-item bound");
    center.MarkRead(center.Items[0]);
    center.Remove(center.Items[1]);
    Assert(!File.Exists(path), "long coalescing window leaves pending state only in memory");

    center.Flush();
    Equal(1, center.PersistenceWriteCount, "explicit flush performs the first persistence immediately");
    Assert(File.Exists(path), "explicit flush creates the JSON file synchronously");

    var loaded = new NotificationCenter(path, TimeSpan.FromMinutes(1));
    loaded.Load();
    Equal(49, loaded.Items.Count, "flushed snapshot file contains the bounded final state");
    Equal(48, loaded.UnreadCount, "flushed snapshot preserves unread state");
    Equal("n59", loaded.Items[0].Title, "50-item bound keeps the newest notifications");
    Assert(loaded.Items[0].IsRead, "flushed snapshot preserves per-item read state");

    center.Clear();
    Equal(0, center.Items.Count, "clear updates the live collection immediately");
    Assert(TryLoad(path, out var beforeFlush) && beforeFlush.Count == 49,
        "clear does not synchronously rewrite the previous JSON file");

    center.Flush();
    Assert(TryLoad(path, out var cleared) && cleared.Count == 0,
        "explicit flush persists an empty notification list");

    center.ResetOnStartup();
    Assert(!File.Exists(path), "ResetOnStartup deletes the JSON file immediately");
    center.Flush();
    Assert(!File.Exists(path), "flush after reset does not resurrect the deleted file");

    loaded.ResetOnStartup();
}

static void TestCorruptFileTolerance()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "notifications.json");
    File.WriteAllText(path, "{not-json", new UTF8Encoding(false));

    var center = new NotificationCenter(path, TimeSpan.FromMinutes(1));
    center.Load();
    Equal(0, center.Items.Count, "corrupt JSON loads as an empty collection");

    center.Add("repaired", "new body", AppNotificationKinds.Warning);
    center.Flush();

    WaitUntil(
        () => TryLoad(path, out var rows) && rows.Count == 1 && rows[0].Title == "repaired",
        TimeSpan.FromSeconds(2),
        "next explicit flush replaces corrupt content");
    center.ResetOnStartup();
}

static void TestHistoryWriteFailure()
{
    using var temp = new TempDirectory();
    var logRoot = Path.Combine(temp.Path, "logs");
    var target = Path.Combine(temp.Path, "synthetic-private-notification-path");
    var center = new NotificationCenter(target, TimeSpan.FromMinutes(1));
    Directory.CreateDirectory(target);
    FailureLog.Configure(logRoot, Path.Combine(temp.Path, "emergency"));
    try
    {
        var notification = center.Add("synthetic-private-title", "synthetic-private-body", AppNotificationKinds.Info);
        center.Flush();
        center.Flush();
        Equal(1, center.Items.Count, "a write failure preserves the live notification");

        Directory.Delete(target);
        center.Flush();
        Assert(TryLoad(target, out var items) && items.Count == 1, "flush after recovery writes the current snapshot");

        var lines = Directory.GetFiles(Path.Combine(logRoot, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
        var first = lines.Single(line => line.Contains("[failure-v1] notification-center.history.publish-json ", StringComparison.Ordinal));
        var recovered = lines.Single(line => line.Contains("[failure-v1] notification-center.history.publish-json-recovered ", StringComparison.Ordinal));
        Equal(notification.Id, first.Split(' ')[6], "the initial failure retains the initiating notification ID");
        Equal(notification.Id, recovered.Split(' ')[6], "failure and recovery share the notification ID");
        Assert(recovered.Contains(" count=2", StringComparison.Ordinal), "recovery counts both failed attempts");
        Assert(!lines.Any(line => line.Contains("synthetic-private-", StringComparison.Ordinal)), "diagnostics omit notification content and file names");

        if (OperatingSystem.IsWindows())
        {
            var replacement = center.Add("replacement", "current message", AppNotificationKinds.Info);
            var previous = File.ReadAllText(target);
            using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                center.Flush();
                Equal(previous, File.ReadAllText(target), "an occupied target retains the previous complete snapshot");
                Assert(!Directory.EnumerateFiles(temp.Path, "*.tmp").Any(), "an unsuccessful publish cleans its temporary file");
            }
            center.Flush();
            Assert(TryLoad(target, out var current) && current.Count == 2 && current[0].Id == replacement.Id,
                "the newest snapshot is published after the lock is released");
        }
    }
    finally
    {
        center.ResetOnStartup();
        FailureLog.Configure(null);
    }
}

static void TestNotificationObserverFaults()
{
    const string sensitive = "synthetic-private-notification-observer";
    using var temp = new TempDirectory();
    var logs = Path.Combine(temp.Path, "logs");
    var target = Path.Combine(temp.Path, "notifications.json");
    var center = new NotificationCenter(target, TimeSpan.FromMinutes(1));
    FailureLog.Configure(logs, Path.Combine(temp.Path, "emergency"));
    try
    {
        var added = 0;
        var changed = 0;
        center.Items.CollectionChanged += (_, _) => throw new IOException(sensitive);
        center.Added += (_, _) => throw new InvalidOperationException(sensitive);
        center.Added += (_, _) => added++;
        center.Changed += (_, _) => throw new InvalidOperationException(sensitive);
        center.Changed += (_, _) => changed++;

        var first = center.Add("initial", "body", AppNotificationKinds.Info);
        var details = new UpdateNotificationDetails("1.0", "1.1", "test", null, "before", "", "");
        var update = center.UpsertUpdate("before", details);
        first.PropertyChanged += (_, _) => throw new IOException(sensitive);
        update.PropertyChanged += (_, _) => throw new IOException(sensitive);
        center.MarkAllRead();
        Equal(0, center.UnreadCount, "a failed binding subscriber does not prevent marking other items as read");

        var refreshed = center.UpsertUpdate("after", details with { Notes = "after" });
        Assert(ReferenceEquals(update, refreshed) && refreshed.Body == "after" && refreshed.Update?.Notes == "after",
            "an update binding failure preserves both parts of the refreshed notification");
        Equal(2, added, "a failing Added observer does not prevent later observers from running");
        Equal(4, changed, "Changed reaches every surviving observer after each completed mutation");

        center.Flush();
        Assert(TryLoad(target, out var rows) && rows.Count == 2 && rows.All(row => row.IsRead) && rows[0].Body == "after",
            "mutations are persisted even when collection, property and application observers throw");
        var journal = Directory.EnumerateFiles(Path.Combine(logs, "failures"), "*.log").SelectMany(File.ReadLines).ToArray();
        foreach (var stage in new[] { "insert-item", "added-observer", "changed-observer", "apply-read-state" })
            Assert(journal.Any(line => line.Contains($" notification-center.{stage} ") && line.Contains($" {first.Id} ")),
                $"{stage} retains the affected notification ID");
        Assert(journal.Any(line => line.Contains(" notification-center.update-details ") && line.Contains($" {update.Id} ")),
            "an update binding fault identifies the updated notification");
        Assert(journal.All(line => !line.Contains(sensitive) && !line.Contains(target)), "fault diagnostics omit callback text and paths");
    }
    finally
    {
        center.ResetOnStartup();
        FailureLog.Configure(null);
    }
}

static void TestDownloadProgress()
{
    var item = new AppNotification();
    var changes = new HashSet<string?>();
    item.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

    Assert(!item.HasProgress && item.ProgressOpacity == 0, "progress starts hidden");
    item.Progress = AppNotification.IndeterminateProgress;
    Assert(item.HasProgress && item.IsProgressIndeterminate && item.ProgressOpacity == 1,
        "waiting for a percentage still shows an active bar");
    Assert(item.ProgressValue == 0 && changes.Contains(nameof(AppNotification.HasProgress))
        && changes.Contains(nameof(AppNotification.IsProgressIndeterminate)), "views receive the initial state");

    changes.Clear();
    item.Progress = 37;
    Assert(item.HasProgress && !item.IsProgressIndeterminate && item.ProgressValue == 37,
        "the bar displays a real percentage when available");
    Assert(changes.Contains(nameof(AppNotification.ProgressValue)), "list bindings receive the percentage");

    item.Progress = AppNotification.IndeterminateProgress;
    Assert(item.IsProgressIndeterminate && item.ProgressValue == 0, "switching download sources clears the old percentage");
    item.Progress = AppNotification.NoProgress;
    Assert(!item.HasProgress && !item.IsProgressIndeterminate && item.ProgressOpacity == 0, "completion hides the progress bar");
}

static void TestUpdateDetails()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "notifications.json");
    var center = new NotificationCenter(path, TimeSpan.FromMinutes(1));
    var oldItem = center.Add("旧通知", "兼容旧正文", AppNotificationKinds.Info);
    var notes = "### 更新内容\n" + string.Join("\n", Enumerable.Range(1, 30)
        .Select(number => $"- 第 {number} 条更新说明及详细内容"));
    Assert(notes.Length > 320, "the fixture exceeds the preview budget");

    var details = new UpdateNotificationDetails("2.0.0", "2.1.0", "stable", null, notes,
        "https://example.org/releases/2.1.0", "https://example.org/yomori-setup.exe");
    var item = center.UpsertUpdate("列表摘要", details);
    center.MarkRead(item);
    item.Progress = 33;
    item.DownloadStatus = "正在下载 33%";

    var refreshed = details with { Notes = notes + "\n最后一条补充说明" };
    Assert(ReferenceEquals(item, center.UpsertUpdate("更新后的摘要", refreshed)), "refresh keeps the live row");
    Assert(item.IsRead && item.Progress == 33, "refresh keeps read state and in-flight progress");
    Equal("正在下载 33%", item.Preview, "the preview shows download status while retaining the notes");
    center.UpsertUpdate("测试版摘要", details with { Channel = "beta" });
    Equal(3, center.Items.Count, "the same version in a different channel uses a separate row");

    center.MarkUnread(item);
    Assert(!item.IsRead, "completion can bring an already read notice to attention again");
    center.MarkRead(item);
    center.Flush();

    var reopened = new NotificationCenter(path, TimeSpan.FromMinutes(1));
    reopened.Load();
    var saved = reopened.Items.Single(row => row.Id == item.Id);
    Equal(refreshed.Notes, saved.Update!.Notes, "saved details contain the entire release body");
    Equal("更新后的摘要", saved.Body, "saved list summary stays separate");
    Assert(saved.IsRead && !saved.HasProgress, "only the durable state is loaded");
    var legacy = reopened.Items.Single(row => row.Id == oldItem.Id);
    Assert(legacy.Update is null && legacy.Body == oldItem.Body, "older rows still have a readable body");
}

static void TestProcessExitFlush()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "notifications.json");
    var executable = Environment.ProcessPath
        ?? throw new InvalidOperationException("test process path is unavailable");
    var startInfo = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    startInfo.ArgumentList.Add("--exit-probe");
    startInfo.ArgumentList.Add(path);

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException("exit probe did not start");
    Assert(process.WaitForExit(10_000), "exit probe finishes promptly");
    Equal(0, process.ExitCode, "exit probe exits cleanly");
    Assert(TryLoad(path, out var rows) && rows.Count == 1 && rows[0].Title == "exit-probe",
        "process exit flushes the latest pending snapshot");
}

static bool TryLoad(string path, out List<AppNotification> rows)
{
    try
    {
        if (!File.Exists(path))
        {
            rows = new List<AppNotification>();
            return false;
        }

        rows = JsonSerializer.Deserialize<List<AppNotification>>(File.ReadAllText(path, Encoding.UTF8),
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? new List<AppNotification>();
        return true;
    }
    catch
    {
        rows = new List<AppNotification>();
        return false;
    }
}

static void WaitUntil(Func<bool> predicate, TimeSpan timeout, string message)
{
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (predicate())
        {
            return;
        }

        Thread.Sleep(20);
    }

    Assert(predicate(), message);
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message}: expected {expected}, actual {actual}");
    }
}

sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Yomori.NotificationChecks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup; assertion failures remain the signal.
        }
    }
}
