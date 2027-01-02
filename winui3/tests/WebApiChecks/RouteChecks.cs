using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Net.Http.Headers;
using Yomori.Web;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal static class RouteChecks
{
    internal static async Task RunAsync(App app, BridgeClient bridge)
    {
        const string origin = "https://192.168.3.130:8443";
        using var client = app.GetTestClient();
        client.BaseAddress = new(origin + "/api/v1/");
        var failed = new List<string>();
        int count = 0;
        void Check(bool value, string name)
        {
            count++;
            if (!value) failed.Add(name);
        }
        async Task<JsonNode> Get(string path, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var result = await client.GetAsync(path);
            Check(result.StatusCode == status, path + " status");
            Check(result.Headers.CacheControl?.NoStore == true, path + " no-store");
            return status == HttpStatusCode.OK ? JsonNode.Parse(await result.Content.ReadAsStringAsync())! : new JsonObject();
        }

        await StaticSiteChecks.RunAsync(app, Check);
        // Compare the real route table, including parameterized paths and verb changes.
        var api = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Where(route => route.RoutePattern.RawText?.StartsWith("/api/", StringComparison.Ordinal) == true)
            .Select(route => (route.Metadata.GetMetadata<IHttpMethodMetadata>() is { } methods
                ? string.Join(",", methods.HttpMethods) : "*") + " " + route.RoutePattern.RawText);
        string[] allowedRoutes = ["GET /api/v1/status", "POST /api/v1/pairing/exchange", "POST /api/v1/session/revoke",
            "GET /api/v1/overview", "GET /api/v1/today", "GET /api/v1/runs", "GET /api/v1/runs/{batch}/events",
            "GET /api/v1/runs/{batch}/logs", "* /api/v1/events", "GET /api/v1/permissions", "POST /api/v1/preflight",
            "POST /api/v1/starts", "POST /api/v1/runs/{batch}/channels/{key}/stop/preflight",
            "POST /api/v1/runs/{batch}/channels/{key}/stop", "GET /api/v1/operations/{operation}", "POST /api/v1/arrangement"];
        Check(api.Order(StringComparer.Ordinal).SequenceEqual(allowedRoutes.Order(StringComparer.Ordinal)),
            "review the Web API allowlist before adding any media, control or other endpoints");
        Check(FixtureEndpoint.Options.Epoch == bridge.Snapshot.Position.Epoch, "TryRead preserves Host epoch");
        var ready = await Get("status");
        Check(ready["ready"]?.GetValue<bool>() == true && ready["paired"]?.GetValue<bool>() == false, "status ready");
        foreach (var path in new[] { "overview", "today", "runs", "runs/batch-a/events", "runs/batch-a/logs", "events", "permissions" })
            await Get(path, HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Add("Origin", origin);
        using (var waiting = await client.PostAsJsonAsync("pairing/exchange",
            new { code = bridge.Sessions.IssueCode().Code, deviceName = "pending-device" }))
        {
            var waitingId = bridge.Sessions.State().Devices.Single().DeviceId;
            var pendingCookie = waiting.Headers.GetValues("Set-Cookie").Single();
            client.DefaultRequestHeaders.Add("Cookie", pendingCookie.Split(';')[0]);
            using var cancelled = await client.PostAsync("session/revoke", null);
            var cleared = SetCookieHeaderValue.Parse(cancelled.Headers.GetValues("Set-Cookie").Single());
            Check(cancelled.StatusCode == HttpStatusCode.NoContent && bridge.Sessions.State().Devices.Length == 0 &&
                !bridge.Sessions.Approve(waitingId, ["channel-a"]), "pending logout must remove desktop approval");
            Check(cleared.Name == SetCookieHeaderValue.Parse(pendingCookie).Name && cleared.Expires <= DateTimeOffset.UtcNow &&
                cleared.Secure && cleared.HttpOnly && cleared.Path == "/" &&
                cleared.SameSite == Microsoft.Net.Http.Headers.SameSiteMode.Strict, "pending logout must expire the same browser cookie");
            Check((await Get("status"))["pending"]?.GetValue<bool>() == false, "cancelled ticket still pending");
            client.DefaultRequestHeaders.Remove("Cookie");
        }
        var code = bridge.Sessions.IssueCode().Code!;
        using var exchange = await client.PostAsJsonAsync("pairing/exchange", new { code, deviceName = "fixture-device" });
        var pending = JsonNode.Parse(await exchange.Content.ReadAsStringAsync())!;
        var device = bridge.Sessions.State().Devices.Single();
        Check(exchange.IsSuccessStatusCode && pending["pending"]?.GetValue<bool>() == true &&
            pending["confirmation"]?.GetValue<string>() == device.Confirmation && pending["token"] == null, "pairing response");
        var cookie = exchange.Headers.GetValues("Set-Cookie").Single();
        var session = SetCookieHeaderValue.Parse(cookie);
        Check(session is { HttpOnly: true, Secure: true, SameSite: Microsoft.Net.Http.Headers.SameSiteMode.Strict }
            && session.Path == "/" && session.Expires == null && session.MaxAge == null, "pending session cookie attributes");
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        Check((await Get("status"))["pending"]?.GetValue<bool>() == true, "status pending");
        await Get("overview", HttpStatusCode.Unauthorized);
        Check(bridge.Sessions.Approve(device.DeviceId, ["channel-a", "channel-b"]), "desktop approval");
        using var status = await client.GetAsync("status");
        var paired = JsonNode.Parse(await status.Content.ReadAsStringAsync())!;
        Check(status.IsSuccessStatusCode && paired["paired"]?.GetValue<bool>() == true && paired["pending"]?.GetValue<bool>() == false,
            "status paired");
        var renewal = SetCookieHeaderValue.Parse(status.Headers.GetValues("Set-Cookie").Single());
        Check(renewal.Name == session.Name && renewal.Value == session.Value && renewal.HttpOnly && renewal.Secure &&
            renewal.Expires?.ToUnixTimeSeconds() == bridge.Sessions.State().Devices.Single().ExpiresAt.ToUnixTimeSeconds(),
            "cookie uses approved lifetime");
        await TaskRouteChecks.RunAsync(client, bridge, device.DeviceId, Check);
        var overview = await Get("overview");
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "remote-web-overview.json")));
        Check(JsonNode.DeepEquals(overview, fixture), "overview matches frontend fixture");
        var today = await Get("today");
        Check(JsonNode.DeepEquals(today["today"], overview["today"]) && JsonNode.DeepEquals(today["todayKey"], overview["todayKey"]), "today contract");
        var history = await Get("runs?offset=50");
        Check(bridge.Last is { Method: "history", Offset: 50 } && history["more"]?.GetValue<bool>() == true &&
            JsonNode.DeepEquals(history["runs"]?[0], overview["active"]), "history page");
        var events = await Get("runs/batch-a/events?offset=25");
        Check(bridge.Last is { Method: "activity", Batch: "batch-a", Offset: 25 } && events["events"] is JsonArray, "activity page");
        var logs = await Get("runs/batch-a/logs?offset=100");
        Check(bridge.Last is { Method: "logs", Batch: "batch-a", Offset: 100 } && logs["lines"] is JsonArray, "logs page");
        await Get("events", HttpStatusCode.BadRequest);
        var ws = app.GetTestServer().CreateWebSocketClient();
        ws.ConfigureRequest = request =>
        {
            request.Headers.Origin = origin;
            request.Headers.Cookie = cookie.Split(';')[0];
        };
        using (var socket = await ws.ConnectAsync(new Uri("wss://192.168.3.130:8443/api/v1/events"), default))
        {
            var buffer = new byte[8192];
            var frame = await socket.ReceiveAsync(buffer, default);
            var body = JsonNode.Parse(buffer.AsSpan(0, frame.Count))!;
            Check(frame.EndOfMessage && body["kind"]?.GetValue<string>() == "snapshot" && JsonNode.DeepEquals(overview, body["data"]),
                "WebSocket and HTTP share the same snapshot schema");
            var refreshed = await socket.ReceiveAsync(buffer, default);
            var update = JsonNode.Parse(buffer.AsSpan(0, refreshed.Count))!;
            Check(refreshed.EndOfMessage && update["data"]?["position"]?["sequence"]?.GetValue<int>() == 43,
                "resync refreshes the WebSocket snapshot");
            Check(bridge.Sessions.Revoke(device.DeviceId), "desktop revocation");
            var closed = await socket.ReceiveAsync(buffer, default);
            Check(closed.MessageType == WebSocketMessageType.Close && bridge.Last is { Method: "changes", Sequence: 43 }
                && bridge.Last.Epoch == bridge.Snapshot.Position.Epoch, "revoked stream closes after cursor check");
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
        }
        await Get("overview", HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Remove("Cookie");
        using var second = await client.PostAsJsonAsync("pairing/exchange",
            new { code = bridge.Sessions.IssueCode().Code, deviceName = "second-device" });
        var secondId = bridge.Sessions.State().Devices.Single().DeviceId;
        Check(bridge.Sessions.Approve(secondId, []), "second device approval");
        client.DefaultRequestHeaders.Add("Cookie", second.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        using var logout = await client.PostAsync("session/revoke", null);
        Check(logout.StatusCode == HttpStatusCode.NoContent && logout.Headers.Contains("Set-Cookie") &&
            bridge.Sessions.State().Devices.Length == 0, "session revoke");
        await Get("overview", HttpStatusCode.Unauthorized);
        await WebPrivacyChecks.RunAsync(app, bridge, Check);
        await MediaCapabilityChecks.RunAsync(app, bridge, Check);
        await EventsChecks.RunAsync(app, bridge, client, Check);
        foreach (var failure in failed) Console.Error.WriteLine("FAIL " + failure);
        Console.WriteLine($"WebApiChecks {count - failed.Count}/{count} checks passed");
        if (failed.Count > 0) throw new InvalidOperationException("Web API contract mismatch");
    }
}
