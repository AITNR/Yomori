using System.Net;
using Microsoft.AspNetCore.Http.Json;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;
using Yomori.WebBridge;

const string SessionCookie = "yomori_lan_session";

return await WebPrivacy.RunAsync(() => RunWebAsync(args));

static async Task<int> RunWebAsync(string[] args)
{
    var observationHint = ObservationStartup.TakeHint(ref args);
    if (!TryRead(args, out var workspace, out var serverDirectory, out var bridgePipe, out var bridgePid, out var endpointOptions, out var error))
    {
        Console.Error.WriteLine(error);
        return 2;
    }
    using var bridgeClient = new BridgeClient(workspace, bridgePipe, bridgePid);
    try { await bridgeClient.VerifyStartupAsync(serverDirectory, endpointOptions.Epoch); }
    catch (Exception)
    {
        Console.Error.WriteLine("web_identity_failed");
        return 3;
    }
    using var endpoint = LanEndpoint.ResolveEndpoint(endpointOptions);
    using var observation = await ObservationStartup.ConnectAsync(observationHint, endpointOptions, bridgePid);
    // The development exception page and default ASP.NET request logs can include the full URL and headers.
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, EnvironmentName = Environments.Production });
    builder.Logging.ClearProviders();
    WebLifetime.ConfigureLimits(builder.WebHost, builder.Services);
    builder.Services.AddSingleton(endpointOptions);
    builder.Services.AddSingleton<WebMediaProjection>();
    builder.Services.AddSingleton<WorkspaceEvents>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkspaceEvents>());
    builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(endpoint.Address, endpointOptions.Port, listen => listen.UseHttps(endpoint.Certificate)));
    builder.Services.Configure<JsonOptions>(options => options.SerializerOptions.WriteIndented = false);
    builder.Services.AddSingleton(bridgeClient);
    if (observation != null) builder.Services.AddSingleton<IObservationService>(observation);
    await using var app = builder.Build();
    var expectedOrigin = new UriBuilder(Uri.UriSchemeHttps, endpointOptions.Address, endpointOptions.Port)
        .Uri.GetLeftPart(UriPartial.Authority);
    app.Use(WebPrivacy.HandleAsync);
    app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
    app.Use(async (context, next) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!endpoint.Allows(context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress) ||
            !string.Equals(context.Request.Host.Host, endpoint.Address.ToString(), StringComparison.OrdinalIgnoreCase) ||
            context.Request.Host.Port.GetValueOrDefault(443) != endpointOptions.Port)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (context.Request.Method is "POST" or "PUT" or "DELETE" || context.WebSockets.IsWebSocketRequest)
        {
            if (!string.Equals(context.Request.Headers.Origin.ToString(), expectedOrigin, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        if (context.Request.ContentLength > WebLifetime.MaxBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        await next();
    });
    app.UseRateLimiter();
    try { app.MapStaticSite(endpointOptions); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
    {
        Console.Error.WriteLine("web_site_invalid");
        return 2;
    }

    app.MapGet("/api/v1/status", async (HttpContext context, BridgeClient bridge, WebMediaProjection media, CancellationToken ct) =>
    {
        var token = context.Request.Cookies[SessionCookie];
        var response = await bridge.CallAsync(new(Guid.NewGuid(), "status", token), ct);
        if (response.Status == "paired" && token != null && response.Grant != null)
            SetSessionCookie(context, token, response.Grant.ExpiresAt);
        return Results.Ok(media.Status(response));
    });

    app.MapPost("/api/v1/pairing/exchange", async (PairingExchangeRequest input, HttpContext context, BridgeClient bridge, CancellationToken ct) =>
    {
        if (input == null || input.Code is not { Length: 6 } || input.DeviceName is not { Length: > 0 and <= 48 })
            return Results.BadRequest(new { error = "invalid_pairing_request" });
        var response = await bridge.CallAsync(new(Guid.NewGuid(), "pair", DeviceName: input.DeviceName.Trim(), Code: input.Code), ct);
        if (response.Ticket == null) return Results.BadRequest(new { error = "pairing_failed" });
        // Approval may happen while the browser is suspended. Only the Bridge expires
        // pending tickets. Persist the cookie once the approved grant deadline is known.
        SetSessionCookie(context, response.Ticket.Token);
        return Results.Ok(new { pending = true, confirmation = response.Ticket.Confirmation, expiresAt = response.Ticket.ExpiresAt });
    });

    app.MapPost("/api/v1/session/revoke", async (HttpContext context, BridgeClient bridge, CancellationToken ct) =>
    {
        var token = context.Request.Cookies[SessionCookie];
        if (token == null) return Results.NoContent();
        var response = await bridge.CallAsync(new(Guid.NewGuid(), "logout", token), ct);
        context.Response.Cookies.Delete(SessionCookie, new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/" });
        return response.Status == "ok" ? Results.NoContent() : Results.StatusCode(StatusCodes.Status401Unauthorized);
    });

    app.MapTaskRoutes(SessionCookie, expectedOrigin);
    if (observation != null) app.MapObservationRoutes(SessionCookie, endpointOptions, endpoint.Allows);
    app.MapGet("/api/v1/overview", async (HttpContext context, BridgeClient bridge, WebMediaProjection media, CancellationToken ct) =>
        await Read(context, bridge, "snapshot", null, 0, ct, response => Results.Ok(media.Snapshot(response))));
    app.MapGet("/api/v1/today", async (HttpContext context, BridgeClient bridge, CancellationToken ct) =>
        await Read(context, bridge, "snapshot", null, 0, ct, response => Results.Ok(new { today = response.Snapshot?.Today, todayKey = response.Snapshot?.TodayKey })));
    app.MapGet("/api/v1/runs", async (HttpContext context, BridgeClient bridge, CancellationToken ct) =>
    {
        var offset = ParseOffset(context.Request.Query["offset"]);
        return await Read(context, bridge, "history", null, offset, ct, response => Results.Ok(new { runs = response.History, more = response.More }));
    });
    app.MapGet("/api/v1/runs/{batch}/events", async (HttpContext context, string batch, BridgeClient bridge, CancellationToken ct) =>
    {
        var offset = ParseOffset(context.Request.Query["offset"]);
        return await Read(context, bridge, "activity", batch, offset, ct, response => Results.Ok(new { events = response.Activity, more = response.More }));
    });
    app.MapGet("/api/v1/runs/{batch}/logs", async (HttpContext context, string batch, BridgeClient bridge, CancellationToken ct) =>
    {
        var offset = ParseOffset(context.Request.Query["offset"]);
        return await Read(context, bridge, "logs", batch, offset, ct, response => Results.Ok(new { lines = response.Lines, more = response.More }));
    });

    app.Map("/api/v1/events", async (HttpContext context, WorkspaceEvents events) =>
    {
        var token = context.Request.Cookies[SessionCookie];
        if (token == null) { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        await events.ConnectAsync(context, token);
    });

    await app.StartAsync();
    var shutdown = app.WaitForShutdownAsync();
    var watchBridge = WebLifetime.WatchBridgeAsync(bridgeClient, app.Lifetime);
    var watchEndpoint = WebLifetime.WatchEndpointAsync(endpoint.IsCurrent, app.Lifetime);
    try
    {
        if (!WebLifetime.IsOnlyListener(app.Urls, endpointOptions) || !endpoint.IsCurrent())
            throw new InvalidOperationException("局域网监听地址或证书无效。");
        var readyResponse = await bridgeClient.CallAsync(new(Guid.NewGuid(), "ready", Epoch: endpointOptions.Epoch),
            app.Lifetime.ApplicationStopping);
        if (readyResponse.Status != "ready") throw new InvalidOperationException("WebBridge 未确认 Web 监听。");
        await shutdown;
    }
    finally
    {
        app.Lifetime.StopApplication();
        await Task.WhenAll(shutdown, watchBridge, watchEndpoint);
    }
    return 0;
}

static async Task<IResult> Read(HttpContext context, BridgeClient bridge, string method, string? batch, int offset, CancellationToken ct, Func<BridgeResponse, IResult> success)
{
    var token = context.Request.Cookies[SessionCookie];
    if (token == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
    var response = await bridge.CallAsync(new(Guid.NewGuid(), method, token, Batch: batch, Offset: offset), ct);
    return response.Status == "ok" ? success(response) : response.Status == "unauthorized" ? Results.StatusCode(StatusCodes.Status401Unauthorized) : Results.Problem(statusCode: 503, title: "暂时无法读取工作区。");
}

static void SetSessionCookie(HttpContext context, string token, DateTimeOffset? expiresAt = null) =>
    context.Response.Cookies.Append(SessionCookie, token, new CookieOptions
    { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, IsEssential = true, Path = "/", Expires = expiresAt });

static int ParseOffset(string? value) => int.TryParse(value, out var offset) ? Math.Clamp(offset, 0, 100000) : 0;
static bool TryRead(string[] args, out Guid workspace, out string server, out string bridge, out int bridgePid, out LanEndpointOptions options, out string error)
{
    workspace = default; server = bridge = string.Empty; options = null!; error = "web_arguments_invalid";
    bridgePid = 0;
    if (args.Length != 22) return false;
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < args.Length; i += 2)
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(args[i], args[i + 1])) return false;
    if (!values.TryGetValue("--workspace", out var raw) || !Guid.TryParse(raw, out workspace) || workspace == Guid.Empty ||
        !values.TryGetValue("--epoch", out raw) || !Guid.TryParse(raw, out var epoch) || epoch == Guid.Empty ||
        !values.TryGetValue("--server", out var serverValue) || string.IsNullOrWhiteSpace(serverValue) ||
        !values.TryGetValue("--bridge-pid", out raw) || !int.TryParse(raw, out bridgePid) || bridgePid <= 0 ||
        !values.TryGetValue("--bridge-pipe", out var bridgeValue) || !values.TryGetValue("--address", out var address) ||
        !values.TryGetValue("--port", out raw) || !int.TryParse(raw, out var port) ||
        !values.TryGetValue("--prefix", out raw) || !int.TryParse(raw, out var prefix) ||
        !values.TryGetValue("--adapter", out var adapter) || !values.TryGetValue("--network", out raw) || !Guid.TryParse(raw, out var network) ||
        !values.TryGetValue("--certificate", out var certificate)) return false;
    server = serverValue;
    bridge = bridgeValue;
    options = new(workspace, epoch, adapter, network, address, prefix, port, certificate);
    return true;
}

public sealed record PairingExchangeRequest(string Code, string DeviceName);
