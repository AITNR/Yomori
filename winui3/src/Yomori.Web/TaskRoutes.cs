using System.Text.Json;
using System.Text.Json.Serialization;
using Yomori.WebBridge;

namespace Yomori.Web;

internal static class TaskRoutes
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed record Start(Guid Generation, Guid Intent, Guid Epoch, string TodayKey, long? Revision,
        string ProfileVersion, string Slot, [property: JsonRequired] string? Channel);
    private sealed record Stop(Guid Generation, Guid Intent, Guid Epoch);
    private sealed record Confirm(Guid Generation, Guid Intent, Guid Epoch, Guid Confirmation);
    private sealed record Edit(Guid Generation, Guid Intent, Guid Epoch, string TodayKey, long? Revision,
        string ProfileVersion, string Slot, string Channel, string Scope, string Action,
        string? TaskId, int? Index, int? Destination, bool? Enabled, Guid? Original);

    internal static void MapTaskRoutes(this IEndpointRouteBuilder app, string cookie, string origin)
    {
        const string stop = "/api/v1/runs/{batch}/channels/{key}/stop";
        app.MapGet("/api/v1/permissions", (HttpContext context, BridgeClient bridge, CancellationToken ct) =>
            CallAsync(context, bridge, cookie, new(Guid.NewGuid(), "permissions"), ct));
        app.MapGet("/api/v1/operations/{operation}", (HttpContext context, BridgeClient bridge, string operation, CancellationToken ct) =>
            Guid.TryParseExact(operation, "D", out var id) && id != Guid.Empty
                ? CallAsync(context, bridge, cookie, new(Guid.NewGuid(), "operation", Operation: id), ct)
                : Task.FromResult(Invalid()));
        MapWrite("/api/v1/preflight", "preflight");
        MapWrite("/api/v1/starts", "start");
        MapWrite(stop + "/preflight", "stop-preflight");
        MapWrite(stop, "stop");
        MapWrite("/api/v1/arrangement", "arrangement");

        void MapWrite(string path, string method) => app.MapPost(path, async (HttpContext context, BridgeClient bridge, CancellationToken ct) =>
        {
            var req = context.Request;
            // Cross-origin forms cannot set this header. No CORS or preflight exemption.
            if (!string.Equals(req.Headers.Origin.ToString(), origin, StringComparison.OrdinalIgnoreCase) ||
                req.Headers["X-Yomori-CSRF"].ToString() != "1" ||
                req.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin")) return Forbidden();
            if (!req.HasJsonContentType() || req.QueryString.HasValue) return Invalid();
            if (req.Cookies[cookie] == null) return Results.Unauthorized();
            BridgeRequest request;
            try
            {
                using var body = await JsonDocument.ParseAsync(req.Body, new() { MaxDepth = 2 }, ct);
                var data = body.RootElement;
                if (data.ValueKind != JsonValueKind.Object) return Invalid();
                var names = new HashSet<string>(StringComparer.Ordinal);
                if (data.EnumerateObject().Any(p => !names.Add(p.Name))) return Invalid();
                request = Parse(method, data, req.RouteValues["batch"] as string, req.RouteValues["key"] as string);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Invalid(); }
            return await CallAsync(context, bridge, cookie, request, ct);
        });
    }

    private static BridgeRequest Parse(string method, JsonElement data, string? batch, string? key)
    {
        var id = Guid.NewGuid();
        string? channel = null;
        if (method is "stop" or "stop-preflight")
        {
            if (!Guid.TryParseExact(batch, "N", out var value) || value == Guid.Empty || batch != value.ToString("N"))
                throw new JsonException();
            channel = key switch
            {
                "local" => "",
                { Length: > 3 and <= 67 } when key.StartsWith("id-", StringComparison.Ordinal) &&
                    key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') => key[3..],
                _ => throw new JsonException()
            };
        }
        switch (method)
        {
            case "preflight":
                var start = data.Deserialize<Start>(Json)!;
                return new(id, method, Epoch: start.Epoch, TaskInput: new(start.Generation, start.Intent,
                    start.Channel, start.Slot, start.TodayKey, start.Revision, start.ProfileVersion));
            case "stop-preflight":
                var stop = data.Deserialize<Stop>(Json)!;
                return new(id, method, Epoch: stop.Epoch, Batch: batch, TaskInput: new(stop.Generation, stop.Intent, channel));
            case "start" or "stop":
                var confirm = data.Deserialize<Confirm>(Json)!;
                return new(id, method, Epoch: confirm.Epoch, Batch: batch, TaskInput: new(confirm.Generation,
                    confirm.Intent, channel, Confirmation: confirm.Confirmation));
            case "arrangement":
                var edit = data.Deserialize<Edit>(Json)!;
                return new(id, method, Epoch: edit.Epoch, TaskInput: new(edit.Generation, edit.Intent, edit.Channel,
                    edit.Slot, edit.TodayKey, edit.Revision, edit.ProfileVersion, Edit: new(edit.Scope, edit.Action,
                        edit.TaskId, edit.Index, edit.Destination, edit.Enabled, edit.Original)));
            default: throw new JsonException();
        }
    }

    private static IResult Invalid() => Results.BadRequest(new { error = "invalid_request" });
    private static IResult Forbidden() => Results.StatusCode(StatusCodes.Status403Forbidden);
    private static IResult Unavailable() => Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> CallAsync(HttpContext context, BridgeClient bridge, string cookie,
        BridgeRequest request, CancellationToken ct)
    {
        if (context.Request.Cookies[cookie] is not { Length: > 0 } token) return Results.Unauthorized();
        if (context.Request.QueryString.HasValue) return Invalid();
        BridgeResponse response;
        try { response = await bridge.CallAsync(request with { Token = token }, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException or
            OperationCanceledException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            // Never retry a write after losing the local reply. Preflight already returned the operation ID.
            return Unavailable();
        }
        return response.Status switch
        {
            "unauthorized" => Results.Unauthorized(),
            "denied" => Forbidden(),
            "invalid" => Invalid(),
            "conflict" or "resync" => Results.Conflict(new { error = "refresh_required" }),
            "ok" when response.Permissions != null => Results.Ok(response.Permissions),
            "ok" when response.Confirmation != null => Results.Ok(response.Confirmation),
            "ok" when response.Receipt != null => Results.Ok(response.Receipt),
            _ => Unavailable()
        };
    }
}
