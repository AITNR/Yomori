using Yomori.Services;

var tests = new (string Name, Func<Task> Run)[]
{
    ("TTL and normalized keys", TestTtlAndNormalizedKeys),
    ("Concurrent lookup coalescing", TestConcurrentCoalescing),
    ("Query failure caching", TestFailureCaching),
    ("Bounded capacity eviction", TestCapacityEviction),
    ("AgentAutoStartTask CSV parsing and user scoping", TestAutoStartTaskParsingAndScoping),
};

var failures = new List<string>();
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures.Add($"{test.Name}: {ex.Message}");
        Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}

Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} test groups passed.");
if (failures.Count > 0)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, failures));
    return 1;
}

return 0;

static Task TestTtlAndNormalizedKeys()
{
    var now = 1000L;
    var queries = 0;
    var cache = new CommandlineKeywordQueryCache(
        _ => { queries++; return true; },
        TimeSpan.FromMilliseconds(750),
        capacity: 4,
        clock: () => now);

    Assert(cache.Lookup("Game.exe"), "first lookup returns the query result");
    Equal(1, queries, "first lookup runs exactly one query");

    now += 749;
    Assert(cache.Lookup("  game.EXE  "), "a fresh case-insensitive entry is reused");
    Equal(1, queries, "fresh cache hit does not start another query");

    now += 1;
    Assert(cache.Lookup("GAME.exe"), "the boundary is refreshed after the TTL expires");
    Equal(2, queries, "expired entry runs a new query at the exact TTL boundary");
    return Task.CompletedTask;
}

static async Task TestConcurrentCoalescing()
{
    var queries = 0;
    var started = new ManualResetEventSlim(false);
    var release = new ManualResetEventSlim(false);
    var cache = new CommandlineKeywordQueryCache(
        _ =>
        {
            if (Interlocked.Increment(ref queries) == 1)
            {
                started.Set();
            }

            release.Wait(TimeSpan.FromSeconds(5));
            return true;
        },
        TimeSpan.FromSeconds(5),
        capacity: 4,
        clock: () => 0);

    var lookups = Enumerable.Range(0, 8)
        .Select(_ => Task.Run(() => cache.Lookup("same-keyword")))
        .ToArray();

    Assert(started.Wait(TimeSpan.FromSeconds(2)), "the first query starts");
    await Task.Delay(100);
    Equal(1, Volatile.Read(ref queries), "concurrent callers join one in-flight query");

    release.Set();
    var results = await Task.WhenAll(lookups).WaitAsync(TimeSpan.FromSeconds(5));
    Assert(results.All(result => result), "every joined caller receives the shared result");
    Equal(1, Volatile.Read(ref queries), "query count stays at one after all callers return");
}

static Task TestFailureCaching()
{
    var now = 0L;
    var queries = 0;
    var cache = new CommandlineKeywordQueryCache(
        _ =>
        {
            queries++;
            throw new InvalidOperationException("query failed");
        },
        TimeSpan.FromMilliseconds(500),
        capacity: 4,
        clock: () => now);

    Assert(!cache.Lookup("broken"), "an exception is exposed as a not-found result");
    Assert(!cache.Lookup("BROKEN"), "the failure result is reused within its TTL");
    Equal(1, queries, "exception result is cached briefly instead of retrying every poll");

    now = 500;
    Assert(!cache.Lookup("broken"), "expired failures are retried");
    Equal(2, queries, "failure retry starts exactly one new query");
    return Task.CompletedTask;
}

static Task TestCapacityEviction()
{
    var now = 0L;
    var queries = 0;
    var cache = new CommandlineKeywordQueryCache(
        _ => { queries++; return true; },
        TimeSpan.FromSeconds(1),
        capacity: 2,
        clock: () => now);

    cache.Lookup("a");
    now = 100;
    cache.Lookup("b");
    Equal(2, queries, "two distinct entries are cached");

    now = 200;
    cache.Lookup("c");
    Equal(3, queries, "a third entry evicts the oldest completed entry");

    now = 300;
    cache.Lookup("b");
    cache.Lookup("c");
    Equal(3, queries, "the two newest entries remain cached");

    cache.Lookup("a");
    Equal(4, queries, "the evicted entry must be queried again");
    return Task.CompletedTask;
}

static Task TestAutoStartTaskParsingAndScoping()
{
    var csv = string.Join("\r\n", new[]
    {
        "\"\\YomoriAgent_Gamer_20a1dbbf\",\"N/A\",\"Ready\"",
        "\"\\YomoriAgent_Gamer_87a9a100\",\"N/A\",\"Ready\"",
        "\"\\YomoriAgent_Gamer\",\"N/A\",\"Ready\"",
        "\"\\YomoriAgent_Gamer2_1acafc0f\",\"N/A\",\"Ready\"",
        "\"\\Microsoft\\Windows\\YomoriAgent_Fake\",\"N/A\",\"Ready\"",
        "\"\\OtherTask\",\"N/A\",\"Ready\"",
        "\"\\yomoriagent_gamer_20a1dbbf\",\"N/A\",\"Ready\"",
    });

    var parsed = AgentAutoStartTask.ParseRootTaskNames(csv);
    Equal(4, parsed.Length, "parses root YomoriAgent_ tasks with leading backslash, ignores subfolders and deduplicates");
    Assert(parsed.Contains("YomoriAgent_Gamer_20a1dbbf"), "strips leading backslash from channel task");
    Assert(parsed.Contains("YomoriAgent_Gamer"), "keeps legacy unsuffixed root task");
    Assert(!parsed.Any(n => n.Contains("Fake", StringComparison.OrdinalIgnoreCase)), "excludes subfolder tasks");

    var ownerA = AgentAutoStartTask.OwnerTagForConfigPath(@"C:\Program Files\Yomori\config.json");
    var ownerB = AgentAutoStartTask.OwnerTagForConfigPath(@"D:\YomoriTest\config.json");
    Assert(ownerA.Length == 12 && ownerB.Length == 12 && ownerA != ownerB, "distinct config paths produce distinct owner tags");

    var xmlA = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", "87a9a100", ownerA);
    var xmlB = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23202", @"C:\ProgramData\Yomori\agent", "bbbb2222", ownerB);
    var xmlAlt = AgentAutoStartTask.BuildXml(
        "Gamer_Alt", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23203", @"C:\ProgramData\Yomori\agent", "cccc3333", ownerB);
    var xmlLegacy = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", "20a1dbbf");

    Assert(AgentAutoStartTask.IsOwnedByConfig(xmlA, ownerA), "config A owns its own Gamer task");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(xmlB, ownerA), "config A must not prune config B task sharing the same Gamer account");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(xmlAlt, ownerA), "config A must not prune Gamer_Alt task from another config");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(xmlLegacy, ownerA), "legacy task without owner tag must be preserved");
    Assert(AgentAutoStartTask.TryReadOwnerTag(xmlLegacy) is null, "legacy XML has no owner tag");

    var logon = AgentAutoStartTask.ReadLogonTask(xmlA, 23201, "127.0.0.1");
    Assert(logon.Enabled && logon.Command == @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe", "owner-tagged XML remains readable by ReadLogonTask");

    // 同名异主保护：两份配置共用 Gamer + default 通道时拒绝覆盖，升级前无标记任务允许原位更新。
    var defaultOwnedByA = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", "default", ownerA);
    Assert(!AgentAutoStartTask.HasConflictingOwner(defaultOwnedByA, ownerA, out _), "same owner can update its own task");
    Assert(AgentAutoStartTask.HasConflictingOwner(defaultOwnedByA, ownerB, out var conflictOwner) && conflictOwner == ownerA,
        "different config must detect conflicting owner on same-named default task");
    Assert(!AgentAutoStartTask.HasConflictingOwner(xmlLegacy, ownerB, out _), "untagged legacy task allows in-place upgrade");

    // 无后缀旧任务迁移保护：仅当明确归属当前配置时允许迁移删除。
    var unsuffixedOwnedByA = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", null, ownerA);
    var unsuffixedLegacy = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", null);
    Assert(AgentAutoStartTask.IsOwnedByConfig(unsuffixedOwnedByA, ownerA), "owned unsuffixed task can be migrated by its owner");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(unsuffixedOwnedByA, ownerB), "other config must not migrate owner A unsuffixed task");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(unsuffixedLegacy, ownerA), "untagged unsuffixed legacy task must not be silently deleted");

    // XML 查询三态分类：确认不存在才允许新建；超时/拒绝访问/空输出一律判 Error 阻止盲目覆盖。
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.Found,
        AgentAutoStartTask.ClassifyTaskXmlQuery(true, 0, defaultOwnedByA), "non-empty exit-0 query is Found");
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(true, 0, "   "), "empty exit-0 query must fail closed as Error");
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.NotFound,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, "ERROR: The system cannot find the file specified."), "EN file-not-found is NotFound");
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.NotFound,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, "错误: 系统找不到指定的文件。"), "ZH-CN file-not-found is NotFound");
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, -1, "schtasks 超时（>15000ms）"), "timeout must fail closed as Error");
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, "ERROR: Access is denied."), "access denied must fail closed as Error");
    Equal(AgentAutoStartTask.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, ""), "empty error text must fail closed as Error");

    // 按需拉起计划任务缺失判定：兼容中/繁/英与 HRESULT，拒绝访问等权限错误不得误判为缺失。
    Assert(AgentAutoStartTask.IsMissingTaskError("错误: 系统找不到指定的文件。"), "ZH-CN missing task error recognized");
    Assert(AgentAutoStartTask.IsMissingTaskError("ERROR: The system cannot find the file specified."), "EN missing task error recognized");
    Assert(AgentAutoStartTask.IsMissingTaskError("0x80070002"), "HRESULT 0x80070002 missing task error recognized");
    Assert(!AgentAutoStartTask.IsMissingTaskError("ERROR: Access is denied."), "access denied must not be classified as missing task");
    return Task.CompletedTask;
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
        throw new InvalidOperationException($"{message}; expected '{expected}', actual '{actual}'");
    }
}
