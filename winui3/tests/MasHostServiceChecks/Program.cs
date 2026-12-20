using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yomori.Services;

var assertions = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine($"PASS {name}");
}

void Throws<T>(Action action, string name) where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        assertions++;
        Console.WriteLine($"PASS {name}");
        return;
    }
    throw new InvalidOperationException(name);
}

async Task ThrowsAsync<T>(Func<Task> action, string name) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        assertions++;
        Console.WriteLine($"PASS {name}");
        return;
    }
    throw new InvalidOperationException(name);
}

static string NewTempRoot()
{
    var path = Path.Combine(Path.GetTempPath(), "yomori-mas-host-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
}

static void CleanRoot(string root)
{
    try
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
}

static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

static JsonObject DownloadData(JsonObject request, bool start = true) =>
    new() { ["request"] = request.DeepClone(), ["start"] = start };

static async Task<JsonObject> WaitDownloadAsync(MasDownloadService service, JsonObject request, bool start = true)
{
    var data = DownloadData(request, start);
    var snapshot = service.Handle(data);
    var deadline = Environment.TickCount64 + 8000;
    while (snapshot["state"]!.GetValue<string>() is "pending" or "running" or "retrying" or "cancelling")
    {
        if (Environment.TickCount64 > deadline) throw new TimeoutException("MAS download did not settle");
        await Task.Delay(10);
        data["start"] = false;
        snapshot = service.Handle(data);
    }
    return snapshot;
}

static bool HasPartFiles(string root) =>
    Directory.Exists(root) && Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories).Any();

static JsonObject GitHubRequest(string suffix = "pkg.zip", string? key = null, string? rid = null,
    string? hash = null) => new()
{
    ["url"] = "https://github.com/BlueArchiveArisHelper/BAAH/releases/download/v1/" + suffix,
    ["key"] = key,
    ["rid"] = rid,
    ["content_hash"] = hash,
};

static HttpResponseMessage BodyResponse(byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
    new(status) { Content = new ByteArrayContent(body) };

// ---------- Download request identity ----------
{
    var request = new MasDownloadRequest("https://example/", "key", null, "SHA256:" + new string('A', 64), "builtin");
    Check(request.CacheKey == "key", "download cache key prefers key");
    Check(request.IdentityType == "hash" && request.Identity == "SHA256:" + new string('A', 64),
        "download identity type hash");
    Check(request.ExpectedSha256 == new string('a', 64), "download expected hash normalized");
    var urlOnly = new MasDownloadRequest("https://example/", null, null, null, null);
    Check(urlOnly.CacheKey == "https://example/" && urlOnly.IdentityType == "null" && urlOnly.Identity is null,
        "download cache key falls back to url and null identity");
    var ridWins = new MasDownloadRequest("https://example/", null, "r1", new string('a', 64), null);
    Check(ridWins.IdentityType == "rid" && ridWins.Identity == "r1", "download rid takes identity priority");
}

// ---------- Download success, verification, re-download ----------
{
    var body = Encoding.UTF8.GetBytes("mas-download-body");
    var handler = new DelegateHandler((_, _) => Task.FromResult(BodyResponse(body)));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler);
        var request = GitHubRequest(rid: "r1", hash: Sha256(body));
        var snapshot = await WaitDownloadAsync(service, request);
        var path = snapshot["path"]?.GetValue<string>();
        Check(snapshot["state"]!.GetValue<string>() == "succeeded", "download success state");
        Check(snapshot["identity_type"]!.GetValue<string>() == "rid" && snapshot["identity"]!.GetValue<string>() == "r1",
            "download snapshot identity");
        Check(snapshot["downloaded"]!.GetValue<long>() == body.Length &&
              snapshot["total"]!.GetValue<long>() == body.Length, "download snapshot byte counts");
        Check(!string.IsNullOrWhiteSpace(path) && path!.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase),
            "download file stays under root");
        Check(File.Exists(path) && File.ReadAllBytes(path!).SequenceEqual(body), "download file verified on disk");
        Check(!HasPartFiles(root), "download success leaves no partial file");

        var firstGeneration = snapshot["generation"]!.GetValue<string>();
        File.Delete(path!);
        var again = await WaitDownloadAsync(service, request, start: false);
        Check(again["state"]!.GetValue<string>() == "succeeded" &&
              again["generation"]!.GetValue<string>() != firstGeneration && File.Exists(again["path"]!.GetValue<string>()),
            "download missing file restarts a new generation");
    }
    finally
    {
        CleanRoot(root);
    }
}

// ---------- Download hash mismatch, size limits, content length mismatch ----------
{
    var body = Encoding.UTF8.GetBytes("corrupted-body");
    var handler = new DelegateHandler((_, _) => Task.FromResult(BodyResponse(body)));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { Attempts = 1 });
        var request = GitHubRequest(hash: Sha256(Encoding.UTF8.GetBytes("expected-other-body")));
        var snapshot = await WaitDownloadAsync(service, request);
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "DownloadHashMismatch" &&
              snapshot["path"] is null, "download hash mismatch fails");
        Check(!HasPartFiles(root), "download hash mismatch cleans partial");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var body = new byte[32];
    var handler = new DelegateHandler((_, _) => Task.FromResult(BodyResponse(body)));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { MaxFileBytes = 16, MaxTotalBytes = 256, Attempts = 1 });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "DownloadSizeLimit",
            "download rejects content length above per-file limit");
        Check(!HasPartFiles(root), "download size limit cleans partial");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var body = new byte[32];
    var handler = new DelegateHandler((_, _) => Task.FromResult(
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ControlledContent(new MemoryStream(body), knownLength: false),
        }));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { MaxFileBytes = 16, MaxTotalBytes = 256, Attempts = 1 });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "DownloadSizeLimit",
            "download rejects streamed body above per-file limit");
        Check(!HasPartFiles(root), "download streamed size limit cleans partial");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var body = new byte[32];
    var handler = new DelegateHandler((_, _) => Task.FromResult(BodyResponse(body)));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { MaxFileBytes = 64, MaxTotalBytes = 16, Attempts = 1 });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "DownloadSizeLimit",
            "download rejects body above total session limit");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var body = Encoding.UTF8.GetBytes("short");
    var handler = new DelegateHandler((_, _) =>
    {
        var response = BodyResponse(body);
        response.Content.Headers.ContentLength = body.Length + 5;
        return Task.FromResult(response);
    });
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { Attempts = 1 });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["path"] is null && !HasPartFiles(root),
            "download content length mismatch fails and cleans partial");
    }
    finally
    {
        CleanRoot(root);
    }
}

// ---------- Download source, path, request validation ----------
{
    var root = NewTempRoot();
    var handler = new DelegateHandler((_, _) => Task.FromResult(BodyResponse([1])));
    try
    {
        await using var service = new MasDownloadService(root, handler);
        void Reject(string url, string name)
        {
            var request = new JsonObject { ["url"] = url };
            Throws<InvalidDataException>(() => service.Handle(DownloadData(request)), name);
        }

        Reject("http://github.com/BlueArchiveArisHelper/BAAH/releases/download/v1/a.zip", "download rejects http");
        Reject("https://user:pass@github.com/BlueArchiveArisHelper/BAAH/releases/download/v1/a.zip",
            "download rejects userinfo");
        Reject("https://github.com:8443/BlueArchiveArisHelper/BAAH/releases/download/v1/a.zip",
            "download rejects non-default port");
        Reject("https://127.0.0.1/BlueArchiveArisHelper/BAAH/a.zip", "download rejects ip host");
        Reject("https://localhost/a.zip", "download rejects localhost");
        Reject("https://example.com/a.zip", "download rejects untrusted host");
        Reject("https://github.com/other/repo/releases/download/v1/a.zip", "download rejects untrusted github repo");
        Reject("https://data.auto-mas.top/other/file", "download restricts auto-mas path prefix");
        Reject("https://data.auto-mas.top/api/v1/files/auto-mas/Client/a.zip?x=1#frag",
            "download rejects fragment");
        Reject("https://data.auto-mas.top/api/v1/files/auto-mas/%2e%2e/secret",
            "download rejects traversal path");
        Reject("https://data.auto-mas.top/api/v1/files/auto-mas/a%5Cb",
            "download rejects backslash path");
        Reject("https://github.com/BlueArchiveArisHelper/BAAH/releases/download/v1/a.zip?x=%0d",
            "download path with control char handled");

        var unregistered = GitHubRequest();
        Throws<InvalidOperationException>(() => service.Handle(DownloadData(unregistered, start: false)),
            "download unregistered poll fails");

        var extra = GitHubRequest();
        extra["unknown"] = "x";
        Throws<InvalidDataException>(() => service.Handle(DownloadData(extra)),
            "download rejects unknown request field");

        var badDownloader = GitHubRequest();
        badDownloader["downloader"] = "curl";
        Throws<InvalidDataException>(() => service.Handle(DownloadData(badDownloader)),
            "download rejects unknown downloader");

        var badHash = GitHubRequest(hash: "abc");
        Throws<InvalidDataException>(() => service.Handle(DownloadData(badHash)),
            "download rejects malformed content hash");

        var valid = GitHubRequest(key: "shared-key");
        var first = service.Handle(DownloadData(valid));
        Check(first["key"]!.GetValue<string>() == "shared-key", "download accepts trusted github source");
        var conflict = GitHubRequest(suffix: "other.zip", key: "shared-key");
        Throws<InvalidOperationException>(() => service.Handle(DownloadData(conflict)),
            "download rejects conflicting request on same key");
        await Task.Delay(100);
    }
    finally
    {
        CleanRoot(root);
    }
}

// ---------- Download redirects ----------
{
    var body = Encoding.UTF8.GetBytes("redirected-body");
    var handler = new DelegateHandler((request, _) =>
    {
        if (request.RequestUri!.Host == "github.com")
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/assets/pkg.bin");
            return Task.FromResult(redirect);
        }
        return Task.FromResult(BodyResponse(body));
    });
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler);
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "succeeded" && handler.Calls == 2,
            "download follows trusted redirect once");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var handler = new DelegateHandler((_, _) =>
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("https://evil.example/pkg.bin");
        return Task.FromResult(redirect);
    });
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { Attempts = 1 });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "InvalidDataException" &&
              handler.Calls == 1,
            "download rejects untrusted redirect without following");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var body = Encoding.UTF8.GetBytes("auto-mas-body");
    var handler = new DelegateHandler((request, _) =>
    {
        if (request.RequestUri!.Host != "data.auto-mas.top") return Task.FromResult(BodyResponse(body));
        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("https://data2.auto-mas.top/api/v1/files/auto-mas/Client/pkg.bin");
        return Task.FromResult(redirect);
    });
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { Attempts = 1 });
        var request = new JsonObject
        {
            ["url"] = "https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download",
        };
        var snapshot = await WaitDownloadAsync(service, request);
        Check(snapshot["state"]!.GetValue<string>() == "succeeded" && handler.Calls == 2,
            "download accepts auto-mas trusted redirect");
    }
    finally
    {
        CleanRoot(root);
    }
}

// ---------- Download cancellation, timeouts, concurrency ----------
{
    var handler = new DelegateHandler((_, _) => Task.FromResult(
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ControlledContent(new HangingStream(), knownLength: false),
        }));
    var root = NewTempRoot();
    try
    {
        var service = new MasDownloadService(root, handler);
        var data = DownloadData(GitHubRequest());
        var snapshot = service.Handle(data);
        var deadline = Environment.TickCount64 + 8000;
        while (!HasPartFiles(root) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            data["start"] = false;
            snapshot = service.Handle(data);
        }
        Check(HasPartFiles(root), "download in-flight writes partial file");
        await service.DisposeAsync();
        Check(!HasPartFiles(root), "download dispose cancels in-flight and cleans partial");
        Check(snapshot["state"]!.GetValue<string>() is "pending" or "running" or "cancelling" or "cancelled",
            "download snapshot before dispose is non-success");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var handler = new DelegateHandler(async (_, token) =>
    {
        await Task.Delay(Timeout.Infinite, token);
        return BodyResponse([1]);
    });
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler, new MasDownloadOptions
        {
            Attempts = 2,
            RetryDelay = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromMilliseconds(60),
        });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "TimeoutException" && handler.Calls == 2,
            "download request timeout retries then fails");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var handler = new DelegateHandler((_, _) => Task.FromResult(
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ControlledContent(new HangingStream(), knownLength: false),
        }));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler, new MasDownloadOptions
        {
            Attempts = 1,
            IdleTimeout = TimeSpan.FromMilliseconds(60),
        });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "TimeoutException" &&
              !HasPartFiles(root),
            "download idle timeout fails and cleans partial");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var handler = new DelegateHandler((_, _) => Task.FromResult(
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ControlledContent(new HangingStream(), knownLength: false),
        }));
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler, new MasDownloadOptions
        {
            Attempts = 3,
            RetryDelay = TimeSpan.Zero,
            TotalTimeout = TimeSpan.FromMilliseconds(80),
        });
        var snapshot = await WaitDownloadAsync(service, GitHubRequest());
        Check(snapshot["state"]!.GetValue<string>() == "failed" &&
              snapshot["error_code"]!.GetValue<string>() == "TimeoutException" &&
              handler.Calls == 1 && !HasPartFiles(root),
            "download total timeout does not retry and cleans partial");
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var active = 0;
    var maxActive = 0;
    var handler = new DelegateHandler(async (_, token) =>
    {
        var current = Interlocked.Increment(ref active);
        if (current > maxActive) maxActive = current;
        firstStarted.TrySetResult();
        await release.Task.WaitAsync(token);
        Interlocked.Decrement(ref active);
        return BodyResponse([1, 2, 3]);
    });
    var root = NewTempRoot();
    try
    {
        await using var service = new MasDownloadService(root, handler,
            new MasDownloadOptions { MaxConcurrent = 1 });
        var firstData = DownloadData(GitHubRequest(suffix: "one.zip"));
        var secondData = DownloadData(GitHubRequest(suffix: "two.zip"));
        service.Handle(firstData);
        service.Handle(secondData);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(80);
        Check(handler.Calls == 1, "download concurrency slot blocks second request");
        release.SetResult();
        var first = await WaitDownloadAsync(service, GitHubRequest(suffix: "one.zip"), start: false);
        var second = await WaitDownloadAsync(service, GitHubRequest(suffix: "two.zip"), start: false);
        Check(first["state"]!.GetValue<string>() == "succeeded" &&
              second["state"]!.GetValue<string>() == "succeeded" &&
              maxActive == 1, "download concurrency limit respected");
    }
    finally
    {
        CleanRoot(root);
    }
}

// ---------- Maintenance contract ----------
{
    var payload = Encoding.UTF8.GetBytes("""
    {
      "schema_version": 1,
      "games": {
        "arknights": {
          "maintenance": {
            "planned_start_at": "2026-12-20T10:00:00+08:00",
            "planned_end_at": "2026-12-20T12:00:00.123456+08:00"
          }
        },
        "endfield": { "maintenance": null },
        "nte": { "maintenance": "ignored" }
      }
    }
    """);
    var parsed = MasMaintenanceService.Parse(payload);
    MasMaintenanceWindow? window = null;
    Check(parsed.Count == 1 && parsed.TryGetValue("arknights", out window), "maintenance parses supported games");
    if (window is null) throw new InvalidOperationException("maintenance window missing");
    Check(window!.Start.Offset == TimeSpan.FromHours(8) && window.End.Offset == TimeSpan.FromHours(8),
        "maintenance keeps explicit offset");
    Check(Regex.IsMatch(MasMaintenanceService.FormatIso(window.Start),
        @"^2026-12-20T10:00:00\+08:00$"), "maintenance start iso format");
    Check(Regex.IsMatch(MasMaintenanceService.FormatIso(window.End),
        @"^2026-12-20T12:00:00\.123456\+08:00$"), "maintenance end iso keeps microseconds");
    Check(DateTimeOffset.TryParse(MasMaintenanceService.FormatIso(window.End), out var roundTrip) &&
          roundTrip == window.End, "maintenance iso round trips");

    void Invalid(string json, string name) =>
        Throws<InvalidDataException>(() => MasMaintenanceService.Parse(Encoding.UTF8.GetBytes(json)), name);

    Invalid("""{"schema_version":1,"games":{"arknights":{"maintenance":{"planned_start_at":"2026-12-20T10:00:00","planned_end_at":"2026-12-20T12:00:00+08:00"}}}}""",
        "maintenance requires explicit timezone");
    Invalid("""{"schema_version":1,"games":{"arknights":{"maintenance":{"planned_start_at":"2026-12-20T12:00:00+08:00","planned_end_at":"2026-12-20T10:00:00+08:00"}}}}""",
        "maintenance rejects start after end");
    Invalid("""{"schema_version":1,"games":{"arknights":{"maintenance":{"planned_start_at":"2026-12-20T10:00:00+08:00","planned_end_at":"2026-12-20T10:00:00+08:00"}}}}""",
        "maintenance rejects equal start and end");
    Invalid("""{"schema_version":2,"games":{}}""", "maintenance rejects schema version");
    Invalid("""{"schema_version":1.0,"games":{}}""", "maintenance rejects non-integer schema version");
    Invalid("""{"schema_version":1}""", "maintenance requires games object");
    Invalid("""{"schema_version":1,"games":{"arknights":{}}}""", "maintenance requires maintenance field");
    Invalid("""not-json""", "maintenance rejects invalid json");
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var windowStart = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
    var windowEnd = windowStart.AddHours(2);
    var payload = Encoding.UTF8.GetBytes($$"""
    {
      "schema_version": 1,
      "games": {
        "arknights": {
          "maintenance": {
            "planned_start_at": "{{windowStart:O}}",
            "planned_end_at": "{{windowEnd:O}}"
          }
        }
      }
    }
    """);
    var calls = 0;
    var handler = new DelegateHandler((_, _) =>
    {
        calls++;
        return Task.FromResult(BodyResponse(payload));
    });
    var now = new ManualTimeProvider(windowStart.ToUniversalTime());
    using var service = new MasMaintenanceService(handler, new MasMaintenanceOptions
    {
        Source = source,
        SuccessTtl = TimeSpan.FromHours(1),
        RetryTtl = TimeSpan.FromSeconds(60),
    }, now);

    var active = await service.GetActiveAsync("arknights", CancellationToken.None);
    Check(active is not null && active.Count == 2, "maintenance returns active window at start");
    Check(active![0]!.GetValue<string>() == MasMaintenanceService.FormatIso(windowStart) &&
          active[1]!.GetValue<string>() == MasMaintenanceService.FormatIso(windowEnd),
        "maintenance window iso values");
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is not null && calls == 1,
        "maintenance success cache avoids refetch");
    Check(await service.GetActiveAsync("endfield", CancellationToken.None) is null, "maintenance missing game returns null");
    Check(await service.GetActiveAsync("wutheringwaves", CancellationToken.None) is null,
        "maintenance unsupported game returns null");
    now.Advance(TimeSpan.FromMinutes(90));
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is not null && calls == 2,
        "maintenance refreshes expired success cache");
    now.Advance(TimeSpan.FromMinutes(30));
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null && calls == 2,
        "maintenance end boundary does not match");
    now.Advance(TimeSpan.FromHours(-3));
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null && calls == 2,
        "maintenance before start returns null");
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var windowStart = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
    var payload = Encoding.UTF8.GetBytes(new JsonObject
    {
        ["schema_version"] = 1,
        ["games"] = new JsonObject
        {
            ["arknights"] = new JsonObject
            {
                ["maintenance"] = new JsonObject
                {
                    ["planned_start_at"] = windowStart.ToString("O"),
                    ["planned_end_at"] = windowStart.AddHours(2).ToString("O"),
                },
            },
        },
    }.ToJsonString());
    var calls = 0;
    var fail = true;
    var handler = new DelegateHandler((_, _) =>
    {
        calls++;
        if (fail) return Task.FromResult(BodyResponse([1], HttpStatusCode.InternalServerError));
        return Task.FromResult(BodyResponse(payload));
    });
    var now = new ManualTimeProvider(windowStart.ToUniversalTime().AddMinutes(1));
    using var service = new MasMaintenanceService(handler, new MasMaintenanceOptions { Source = source }, now);
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null && calls == 1,
        "maintenance HTTP failure degrades to null");
    fail = false;
    now.Advance(TimeSpan.FromSeconds(30));
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null && calls == 1,
        "maintenance failure retry TTL holds");
    now.Advance(TimeSpan.FromSeconds(60));
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is not null && calls == 2,
        "maintenance retries after failure TTL");
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var payload = Encoding.UTF8.GetBytes("""{"schema_version":1,"games":{}}""");
    var handler = new DelegateHandler((_, _) =>
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("https://evil.example/maintain.json");
        return Task.FromResult(redirect);
    });
    using var service = new MasMaintenanceService(handler, new MasMaintenanceOptions { Source = source });
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null,
        "maintenance rejects untrusted redirect and degrades");
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var windowStart = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
    var payload = Encoding.UTF8.GetBytes(new JsonObject
    {
        ["schema_version"] = 1,
        ["games"] = new JsonObject
        {
            ["arknights"] = new JsonObject
            {
                ["maintenance"] = new JsonObject
                {
                    ["planned_start_at"] = windowStart.ToString("O"),
                    ["planned_end_at"] = windowStart.AddHours(2).ToString("O"),
                },
            },
        },
    }.ToJsonString());
    var etag = "\"maintenance-v1\"";
    var calls = 0;
    var ifNoneMatch = false;
    var handler = new DelegateHandler((request, _) =>
    {
        calls++;
        var header = request.Headers.IfNoneMatch.ToString();
        if (header == etag)
        {
            ifNoneMatch = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        }
        var response = BodyResponse(payload);
        response.Headers.TryAddWithoutValidation("ETag", etag);
        return Task.FromResult(response);
    });
    var cacheRoot = NewTempRoot();
    try
    {
        var cachePath = Path.Combine(cacheRoot, "maintenance.json");
        var now = new ManualTimeProvider(windowStart.ToUniversalTime().AddMinutes(1));
        using (var service = new MasMaintenanceService(handler, new MasMaintenanceOptions
        {
            Source = source,
            CachePath = cachePath,
        }, now))
        {
            var active = await service.GetActiveAsync("arknights", CancellationToken.None);
            Check(active is not null && calls == 1 && File.Exists(cachePath),
                "maintenance caches content and etag");
        }
        using (var restarted = new MasMaintenanceService(new DelegateHandler((_, _) =>
                   throw new InvalidOperationException("cached maintenance must not refetch")),
            new MasMaintenanceOptions { Source = source, CachePath = cachePath }, now))
        {
            var active = await restarted.GetActiveAsync("arknights", CancellationToken.None);
            Check(active is not null && calls == 1,
                "maintenance persists valid cache across service instances");
        }
        now.Advance(TimeSpan.FromMinutes(90));
        using (var refreshed = new MasMaintenanceService(handler, new MasMaintenanceOptions
        {
            Source = source,
            CachePath = cachePath,
        }, now))
        {
            var active = await refreshed.GetActiveAsync("arknights", CancellationToken.None);
            Check(active is not null && calls == 2 && ifNoneMatch,
                "maintenance refreshes expired cache with If-None-Match and handles 304");
        }
    }
    finally
    {
        CleanRoot(cacheRoot);
    }
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var calls = 0;
    var handler = new DelegateHandler((_, _) =>
    {
        calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
    });
    using var service = new MasMaintenanceService(handler, new MasMaintenanceOptions
    {
        Source = source,
        RetryTtl = TimeSpan.FromMilliseconds(100),
    });
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null && calls == 1,
        "maintenance 304 without valid cache degrades instead of succeeding");
    await Task.Delay(150);
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null && calls == 2,
        "maintenance 304 without cache retries after failure ttl");
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var handler = new DelegateHandler(async (_, token) =>
    {
        await Task.Delay(Timeout.Infinite, token);
        return BodyResponse([1]);
    });
    using var service = new MasMaintenanceService(handler, new MasMaintenanceOptions
    {
        Source = source,
        Timeout = TimeSpan.FromMilliseconds(60),
    });
    Check(await service.GetActiveAsync("arknights", CancellationToken.None) is null,
        "maintenance timeout degrades to null");
}
{
    var source = new Uri("https://data.auto-mas.top/api/v1/files/auto-mas/Client/maintain-json/download");
    var handler = new DelegateHandler(async (_, token) =>
    {
        await Task.Delay(Timeout.Infinite, token);
        return BodyResponse([1]);
    });
    using var service = new MasMaintenanceService(handler, new MasMaintenanceOptions { Source = source });
    using var cancellation = new CancellationTokenSource();
    var task = service.GetActiveAsync("arknights", cancellation.Token);
    await Task.Delay(50);
    cancellation.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => task, "maintenance caller cancellation propagates");
    var cancelled = new CancellationToken(true);
    await ThrowsAsync<OperationCanceledException>(
        () => service.GetActiveAsync("arknights", cancelled), "maintenance pre-cancelled token propagates");
    await ThrowsAsync<InvalidDataException>(
        () => service.GetActiveAsync("bad game", CancellationToken.None), "maintenance rejects invalid game token");
}

// ---------- OkNte path projection ----------
{
    var root = NewTempRoot();
    try
    {
        var exe = Path.Combine(root, "ok-nte.exe");
        File.WriteAllBytes(exe, Array.Empty<byte>());
        var selectedExe = MasScriptPathProjection.ResolveLocalOkNte(exe, new JsonObject());
        Check(selectedExe.Folder == Path.GetFullPath(root) &&
              selectedExe.ScriptFile == Path.GetFullPath(exe), "oknte local resolves executable");

        var profile = new JsonObject
        {
            ["Script"] = new JsonObject { ["ScriptPath"] = exe },
        };
        var fromFolder = MasScriptPathProjection.ResolveLocalOkNte(root, profile);
        Check(fromFolder.Folder == Path.GetFullPath(root) &&
              fromFolder.ScriptFile == Path.GetFullPath(exe), "oknte local folder uses profile script");

        var outside = Path.Combine(Path.GetTempPath(), "yomori-mas-outside.exe");
        var outsideProfile = new JsonObject
        {
            ["Script"] = new JsonObject { ["ScriptPath"] = outside },
        };
        Throws<FileNotFoundException>(
            () => MasScriptPathProjection.ResolveLocalOkNte(root, outsideProfile),
            "oknte local rejects profile script outside folder");
        Throws<FileNotFoundException>(
            () => MasScriptPathProjection.ResolveLocalOkNte(Path.Combine(root, "missing.exe"), profile),
            "oknte local rejects missing executable");
        Throws<InvalidDataException>(
            () => MasScriptPathProjection.ResolveLocalOkNte("bad\0path", profile),
            "oknte local rejects invalid path");
        if (OperatingSystem.IsWindows())
        {
            Throws<InvalidOperationException>(
                () => MasScriptPathProjection.ResolveLocalOkNte(@"\\server\share\ok-nte.exe", profile),
                "oknte local rejects UNC path");
            var extended = @"\\?\C:\yomori-missing-" + Guid.NewGuid().ToString("N") + @"\ok-nte.exe";
            Throws<FileNotFoundException>(
                () => MasScriptPathProjection.ResolveLocalOkNte(extended, profile),
                "oknte local accepts extended drive prefix lexically");
            var actual = MasScriptPathProjection.ResolveLocalOkNte(@"\\?\" + exe, new JsonObject());
            Check(actual.Folder == Path.GetFullPath(root) && actual.ScriptFile == Path.GetFullPath(exe),
                "oknte local resolves existing executable with extended prefix");
            var expandedProfile = new JsonObject
            {
                ["Script"] = new JsonObject { ["ScriptPath"] = @"\\?\" + exe },
            };
            var fromExtended = MasScriptPathProjection.ResolveLocalOkNte(root, expandedProfile);
            Check(fromExtended.Folder == Path.GetFullPath(root) &&
                  fromExtended.ScriptFile == Path.GetFullPath(exe),
                "oknte local matches extended profile script under folder");
        }
    }
    finally
    {
        CleanRoot(root);
    }
}
{
    static JsonObject Profile(string path) => new()
    {
        ["Script"] = new JsonObject { ["ScriptPath"] = path },
    };

    var file = MasScriptPathProjection.ResolveRemoteOkNte(@"D:\Games\ok-nte\ok-nte.exe", new JsonObject());
    Check(file.Folder == @"D:\Games\ok-nte" && file.ScriptFile == @"D:\Games\ok-nte\ok-nte.exe",
        "oknte remote resolves program path");
    var slashes = MasScriptPathProjection.ResolveRemoteOkNte("D:/Games/ok-nte/ok-nte.exe", new JsonObject());
    Check(slashes.Folder == @"D:\Games\ok-nte" && slashes.ScriptFile == @"D:\Games\ok-nte\ok-nte.exe",
        "oknte remote normalizes forward slashes");
    var unc = MasScriptPathProjection.ResolveRemoteOkNte(@"\\server\share\games\ok-nte.exe", new JsonObject());
    Check(unc.Folder == @"\\server\share\games", "oknte remote resolves UNC program path");
    var extendedUnc = MasScriptPathProjection.ResolveRemoteOkNte(
        @"\\?\UNC\server\share\games\ok-nte.exe", new JsonObject());
    Check(extendedUnc.Folder == @"\\server\share\games" &&
          extendedUnc.ScriptFile == @"\\server\share\games\ok-nte.exe",
        "oknte remote normalizes extended UNC path");
    var fromFolder = MasScriptPathProjection.ResolveRemoteOkNte(@"D:\Games\ok-nte",
        Profile(@"D:\Games\ok-nte\ok-nte.exe"));
    Check(fromFolder.Folder == @"D:\Games\ok-nte", "oknte remote folder resolves profile script");
    var dottedFolder = MasScriptPathProjection.ResolveRemoteOkNte(@"D:\Games\ok-nte v1.2",
        Profile(@"D:\Games\ok-nte v1.2\ok-nte.exe"));
    Check(dottedFolder.ScriptFile == @"D:\Games\ok-nte v1.2\ok-nte.exe",
        "oknte remote folder with dot resolves via profile");
    Throws<InvalidDataException>(
        () => MasScriptPathProjection.ResolveRemoteOkNte(@"D:\Games\ok-nte", new JsonObject()),
        "oknte remote folder requires profile script");
    Throws<InvalidDataException>(
        () => MasScriptPathProjection.ResolveRemoteOkNte(@"D:\Games\..\evil.exe", new JsonObject()),
        "oknte remote rejects traversal segment");
    Throws<InvalidDataException>(
        () => MasScriptPathProjection.ResolveRemoteOkNte(@"Games\ok-nte.exe", new JsonObject()),
        "oknte remote rejects relative path");
    Throws<InvalidDataException>(
        () => MasScriptPathProjection.ResolveRemoteOkNte(@"\\.\C:\Games\ok-nte.exe", new JsonObject()),
        "oknte remote rejects device path");
    if (OperatingSystem.IsWindows())
    {
        Throws<InvalidDataException>(
            () => MasScriptPathProjection.ResolveRemoteOkNte(@"D:\Games\bad<name>\ok-nte.exe", new JsonObject()),
            "oknte remote rejects invalid segment characters");
    }
    Throws<InvalidDataException>(
        () => MasScriptPathProjection.ResolveRemoteOkNte(@"D:\" + new string('a', 1100) + ".exe", new JsonObject()),
        "oknte remote rejects overlong path");
}
{
    Check(MasScriptPathProjection.IsReservedScriptField("OkNte", "Info", "RootPath") &&
          MasScriptPathProjection.IsReservedScriptField("oknte", "Script", "ScriptPath") &&
          !MasScriptPathProjection.IsReservedScriptField("BetterGI", "Info", "RootPath") &&
          !MasScriptPathProjection.IsReservedScriptField("OkNte", "Script", "ConfigPath"),
        "oknte reserved script fields");

    JsonObject ProjectBoth(JsonObject source)
    {
        var result = new JsonObject();
        if (source["Info"] is JsonObject info)
            result["Info"] = new JsonObject { ["RootPath"] = info["RootPath"]?.DeepClone() };
        if (source["Script"] is JsonObject script)
            result["Script"] = new JsonObject { ["ScriptPath"] = script["ScriptPath"]?.DeepClone() };
        return result;
    }
    var config = new JsonObject
    {
        ["Info"] = new JsonObject { ["Name"] = "keep" },
        ["Script"] = new JsonObject { ["ConfigPathMode"] = "Folder" },
    };
    MasScriptPathProjection.ApplyOkNte(config, @"D:\Games\ok-nte", @"D:\Games\ok-nte\ok-nte.exe", ProjectBoth);
    Check(config["Info"]!["RootPath"]!.GetValue<string>() == @"D:\Games\ok-nte" &&
          config["Script"]!["ScriptPath"]!.GetValue<string>() == @"D:\Games\ok-nte\ok-nte.exe" &&
          config["Info"]!["Name"]!.GetValue<string>() == "keep" &&
          config["Script"]!["ConfigPathMode"]!.GetValue<string>() == "Folder",
        "oknte apply projects both paths and preserves other fields");

    JsonObject ProjectRootOnly(JsonObject source)
    {
        var result = new JsonObject();
        if (source["Info"] is JsonObject info)
            result["Info"] = new JsonObject { ["RootPath"] = info["RootPath"]?.DeepClone() };
        return result;
    }
    Throws<NotSupportedException>(
        () => MasScriptPathProjection.ApplyOkNte(new JsonObject(), @"D:\Games", @"D:\Games\ok-nte.exe",
            ProjectRootOnly),
        "oknte apply rejects schema without Script.ScriptPath projection");
    Throws<NotSupportedException>(
        () => MasScriptPathProjection.ApplyOkNte(new JsonObject(), "", @"D:\Games\ok-nte.exe", ProjectBoth),
        "oknte apply rejects missing folder");
}

// ---------- MAS service plugin bridge ----------
{
    Check(MasServicePlugins.Normalize(null).Count == 0, "service plugins null normalizes to empty");
    var source = new JsonArray(new JsonObject
    {
        ["name"] = "obs save replay",
        ["module"] = "obs_service.plugin:ReplayPlugin",
        ["phase"] = "after",
        ["config"] = new JsonObject { ["mode"] = "original", ["retries"] = 2 },
        ["plugin_package"] = "auto-mas-obs-service",
        ["plugin_hash"] = new string('a', 64),
    });
    var normalized = MasServicePlugins.Normalize(source);
    Check(normalized.Count == 1, "service plugin count preserved");
    var entry = (JsonObject)normalized[0]!;
    Check(entry.Count == 6 &&
          entry["name"]!.GetValue<string>() == "obs save replay" &&
          entry["module"]!.GetValue<string>() == "obs_service.plugin:ReplayPlugin" &&
          entry["phase"]!.GetValue<string>() == "after" &&
          entry["plugin_package"]!.GetValue<string>() == "auto-mas-obs-service" &&
          entry["plugin_hash"]!.GetValue<string>() == new string('a', 64),
        "service plugin keeps exactly six fields");
    Check(entry["config"]!["mode"]!.GetValue<string>() == "original", "service plugin config preserved");
    var sourceConfig = (JsonObject)source[0]!["config"]!;
    sourceConfig["mode"] = "mutated";
    Check(entry["config"]!["mode"]!.GetValue<string>() == "original", "service plugin config deep cloned");

    var defaults = MasServicePlugins.Normalize(new JsonArray(new JsonObject
    {
        ["name"] = "provider",
        ["module"] = "provider_main:Plugin",
        ["plugin_package"] = "auto-mas-provider",
        ["plugin_hash"] = new string('b', 64),
    }));
    var defaultEntry = (JsonObject)defaults[0]!;
    Check(defaultEntry["phase"]!.GetValue<string>() == "before" &&
          defaultEntry.ContainsKey("config") && defaultEntry["config"] is null,
        "service plugin defaults phase and null config");

    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["plugin_package"] = "auto-mas-provider",
        })),
        "service plugin rejects incomplete package metadata");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
            ["path"] = @"C:\outside",
        })),
        "service plugin rejects unknown fields");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
        }, new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Other",
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
        })),
        "service plugin rejects duplicate names");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider-main:Plugin",
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
        })),
        "service plugin rejects invalid module");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["phase"] = "during",
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
        })),
        "service plugin rejects invalid phase");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('B', 64),
        })),
        "service plugin rejects uppercase hash");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["config"] = new JsonArray(),
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
        })),
        "service plugin rejects non-object config");
    Throws<InvalidDataException>(
        () => MasServicePlugins.Normalize(new JsonArray(new JsonObject
        {
            ["name"] = "provider",
            ["module"] = "provider_main:Plugin",
            ["config"] = new JsonObject { ["blob"] = new string('x', 512 * 1024) },
            ["plugin_package"] = "auto-mas-provider",
            ["plugin_hash"] = new string('b', 64),
        })),
        "service plugin rejects oversized config");
}

// ---------- MAS shared slots across hosts ----------
{
    const string sid = "S-1-5-21-1-2-3-1001";
    const string package = "auto-mas-shared-slots";
    const string folder = @"C:\Games\SharedScript";

    using var first = new MasSharedSlots("local", sid, package, folder);
    using var second = new MasSharedSlots("local", sid, package, folder);
    var initial = first.PublishAndMerge(new[] { "user-a" }, new[] { 4, 2, 2 });
    Check(initial.SequenceEqual(new[] { 2, 4 }), "shared slots deduplicate and sort");

    var merged = second.PublishAndMerge(new[] { "user-b" }, new[] { 3, 4 });
    Check(merged.SequenceEqual(new[] { 2, 3, 4 }), "shared slots merge across hosts");
    Check(second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>())
              .SequenceEqual(new[] { 2, 3, 4 }),
        "shared slot query without owner preserves existing claims");

    first.PublishAndMerge(new[] { "user-a" }, new[] { 5 });
    Check(second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>())
              .SequenceEqual(new[] { 3, 4, 5 }),
        "shared slot republish replaces that owner's old claim");

    first.ReleaseUser("user-a");
    Check(second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>())
              .SequenceEqual(new[] { 3, 4 }),
        "shared slot release removes only the released owner");

    first.PublishAndMerge(new[] { "user-a", "user-c" }, new[] { 7 });
    Check(second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>()).Contains(7),
        "shared slots publish to every leased owner");
    first.ReleaseUser("user-a");
    Check(second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>()).Contains(7),
        "shared slot survives while another owner still holds it");
    first.ReleaseUser("user-c");
    Check(!second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>()).Contains(7),
        "shared slot disappears after every owner releases");

    using var otherFolder = new MasSharedSlots("local", sid, package, @"C:\Games\Other");
    using var otherPackage = new MasSharedSlots("local", sid, "auto-mas-other", folder);
    using var otherSid = new MasSharedSlots("local", "S-1-5-21-1-2-3-1002", package, folder);
    using var remote = new MasSharedSlots("remote", sid, package, folder);
    otherFolder.PublishAndMerge(new[] { "folder" }, new[] { 11 });
    otherPackage.PublishAndMerge(new[] { "package" }, new[] { 12 });
    otherSid.PublishAndMerge(new[] { "sid" }, new[] { 13 });
    remote.PublishAndMerge(new[] { "remote" }, new[] { 14 });
    var isolated = second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>());
    Check(isolated.SequenceEqual(new[] { 3, 4 }) &&
          !isolated.Contains(11) && !isolated.Contains(12) &&
          !isolated.Contains(13) && !isolated.Contains(14),
        "shared slots isolate folder, package, SID and local/remote scope");

    using var remoteHostA = new MasSharedSlots("remote:generation-a", sid, package, folder);
    using var remoteHostATask = new MasSharedSlots("remote:generation-a", sid, package, folder);
    using var remoteHostB = new MasSharedSlots("remote:generation-b", sid, package, folder);
    remoteHostA.PublishAndMerge(new[] { "remote-a" }, new[] { 21 });
    Check(remoteHostATask.PublishAndMerge(new[] { "remote-a-task" }, new[] { 22 })
              .SequenceEqual(new[] { 21, 22 }),
        "remote shared slots merge within the same agent generation");
    Check(remoteHostB.PublishAndMerge(new[] { "remote-b" }, new[] { 23 })
              .SequenceEqual(new[] { 23 }),
        "remote shared slots isolate identical SID on different agent connections");

    first.Dispose();
    Check(second.PublishAndMerge(Array.Empty<string>(), Array.Empty<int>())
              .SequenceEqual(new[] { 3, 4 }),
        "dispose reclaims all shared slots from one host");
    Throws<ObjectDisposedException>(
        () => first.PublishAndMerge(new[] { "user-a" }, new[] { 8 }),
        "disposed shared slot coordinator rejects publication");
    first.ReleaseUser("user-a");
}
{
    using var coordinator = new MasSharedSlots("local", "sid", "auto-mas-test", @"C:\Test");
    Throws<ArgumentException>(
        () => coordinator.PublishAndMerge(Array.Empty<string>(), new[] { 1 }),
        "shared slots require an owner for non-empty slots");
    Throws<ArgumentException>(
        () => new MasSharedSlots("", "sid", "auto-mas-test", @"C:\Test"),
        "shared slots reject empty scope");
    Throws<ArgumentException>(
        () => new MasSharedSlots("local", "sid", "auto-mas-test", " "),
        "shared slots reject empty folder");
}
{
    var ordinary = new JsonObject();
    MasRunPolicy.ApplyExecutionProfile(ordinary, inheritAdmin: false);
    Check((string?)ordinary["execution_privilege"] == "ordinary" &&
          (int?)ordinary["policy_version"] == 1,
        "ordinary run request declares ordinary privilege and policy version");
    var inherited = new JsonObject();
    MasRunPolicy.ApplyExecutionProfile(inherited, inheritAdmin: true);
    Check((string?)inherited["execution_privilege"] == "inherit-admin" &&
          (int?)inherited["policy_version"] == 1,
        "inherit-admin run request declares inherited privilege and policy version");
    Check(MasRunPolicy.ExecutionPrivilege(false) == "ordinary" &&
          MasRunPolicy.ExecutionPrivilege(true) == "inherit-admin",
        "execution privilege wire values stay stable");
    Check(MasRunPolicy.WorkerTokenAccepted(false, elevated: false, localSystem: false) &&
          !MasRunPolicy.WorkerTokenAccepted(false, elevated: true, localSystem: false),
        "ordinary workers require a non-elevated token");
    Check(MasRunPolicy.WorkerTokenAccepted(true, elevated: true, localSystem: false) &&
          !MasRunPolicy.WorkerTokenAccepted(true, elevated: false, localSystem: false),
        "inherit-admin workers require an elevated token");
    Check(!MasRunPolicy.WorkerTokenAccepted(true, elevated: true, localSystem: true) &&
          !MasRunPolicy.WorkerTokenAccepted(false, elevated: false, localSystem: true),
        "LocalSystem is rejected in both privilege profiles");
    Check(MasRunPolicy.AllowsServicePlugins(false, 2) &&
          MasRunPolicy.AllowsServicePlugins(true, 0) &&
          !MasRunPolicy.AllowsServicePlugins(true, 1),
        "inherit-admin plugins reject extra service plugins");
}

Console.WriteLine($"MasHostServiceChecks passed: {assertions} assertions");

sealed class DelegateHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
    private int _calls;

    internal DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        _send = send;

    internal int Calls => Volatile.Read(ref _calls);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return _send(request, cancellationToken);
    }
}

sealed class ControlledContent : HttpContent
{
    private readonly Stream _stream;
    private readonly bool _knownLength;

    internal ControlledContent(Stream stream, bool knownLength)
    {
        _stream = stream;
        _knownLength = knownLength;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        _stream.CopyToAsync(stream);

    protected override bool TryComputeLength(out long length)
    {
        if (_knownLength)
        {
            length = _stream.Length;
            return true;
        }
        length = 0;
        return false;
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(_stream);

    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_stream);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _stream.Dispose();
        base.Dispose(disposing);
    }
}

sealed class HangingStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    internal ManualTimeProvider(DateTimeOffset now) => _now = now;

    internal void Advance(TimeSpan delta) => _now += delta;

    public override DateTimeOffset GetUtcNow() => _now;
}
